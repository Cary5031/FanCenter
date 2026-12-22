using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace FanCenter.Web;

/// <summary>
/// 入口網站登入的金鑰對與解密：標準 HPKE（RFC 9180）Base 模式，
/// KEM = MLKEM768-X25519（X-Wing，0x647a）、KDF = HKDF-SHA256、AEAD = AES-256-GCM，單一訊息（序號 0）。
/// .NET 沒有內建 HPKE，所以用內建的 ML-KEM、X25519、SHA3、HKDF、AES-GCM 依規格組起來。
/// </summary>
public sealed class HandoffKey : IDisposable
{
    public const string Suite = "HPKE-Base/MLKEM768-X25519/HKDF-SHA256/AES-256-GCM";

    private const int MlKemSeedSize = 64;
    private const int MlKemCiphertextSize = 1088;
    private const int X25519Size = 32;
    private const int EncapsulatedSize = MlKemCiphertextSize + X25519Size;
    private const int TagSize = 16;

    private static readonly ECCurve X25519 = ECCurve.CreateFromFriendlyName("curve25519");
    private static readonly byte[] SuiteId = [.. "HPKE"u8, 0x64, 0x7a, 0x00, 0x01, 0x00, 0x02];

    private readonly MLKem _mlKem;
    private readonly ECDiffieHellman _x25519;
    private readonly byte[] _x25519Public;
    private readonly Lock _gate = new();

    /// <param name="secret">ML-KEM-768 種子（64 bytes）與 X25519 私鑰（32 bytes，已 clamp）。</param>
    public HandoffKey(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != MlKemSeedSize + X25519Size)
        {
            throw new CryptographicException("私鑰長度不正確");
        }

        _mlKem = MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, secret[..MlKemSeedSize]);

        // 不附公鑰時由 CNG 計算；CNG 這時只接受已 clamp 的私鑰
        var scalar = secret[MlKemSeedSize..].ToArray();
        scalar[0] &= 0xF8;
        scalar[31] = (byte)((scalar[31] & 0x7F) | 0x40);
        _x25519 = ECDiffieHellman.Create(new ECParameters { Curve = X25519, D = scalar });
        CryptographicOperations.ZeroMemory(scalar);
        _x25519Public = _x25519.ExportParameters(false).Q.X!;

        PublicKey = [.. _mlKem.ExportEncapsulationKey(), .. _x25519Public];
        Kid = Convert.ToHexStringLower(SHA256.HashData(PublicKey))[..16];
    }

    /// <summary>ML-KEM 需要 Windows 11 24H2 以後（含 2025 年底的更新）。</summary>
    public static bool IsSupported => MLKem.IsSupported && SHA3_256.IsSupported;

    /// <summary>ML-KEM-768 公鑰（1184 bytes）接 X25519 公鑰（32 bytes）。</summary>
    public byte[] PublicKey { get; }

    /// <summary>公鑰 SHA-256 的前 16 個十六進位字元。</summary>
    public string Kid { get; }

    /// <summary>讀取私鑰檔；沒有就產生一把。檔案內容不對時丟例外，不會覆蓋。</summary>
    public static HandoffKey LoadOrCreate(string path)
    {
        byte[] secret;
        if (File.Exists(path))
        {
            secret = File.ReadAllBytes(path);
        }
        else
        {
            using var mlKem = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
            using var x25519 = ECDiffieHellman.Create(X25519);
            secret = [.. mlKem.ExportPrivateSeed(), .. x25519.ExportParameters(true).D!];
            WritePrivateFile(path, secret);
        }

        try
        {
            return new HandoffKey(secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>解密 <c>enc || ct</c>。內容被改過、或不是用這把公鑰與這個 info 加密的，都會丟例外（型別不固定）。</summary>
    public byte[] Open(ReadOnlySpan<byte> message, ReadOnlySpan<byte> info)
    {
        if (message.Length < EncapsulatedSize + TagSize)
        {
            throw new CryptographicException("內容太短");
        }

        var mlKemCiphertext = message[..MlKemCiphertextSize];
        var x25519Ephemeral = message[MlKemCiphertextSize..EncapsulatedSize].ToArray();
        var ciphertext = message[EncapsulatedSize..];

        byte[] shared;
        lock (_gate)
        {
            var mlKemShared = _mlKem.Decapsulate(mlKemCiphertext.ToArray());
            using var peer = ImportPublic(x25519Ephemeral);
            shared = Combine(mlKemShared, _x25519.DeriveRawSecretAgreement(peer.PublicKey), x25519Ephemeral, _x25519Public);
        }

        var (key, nonce) = Schedule(shared, info);
        var plaintext = new byte[ciphertext.Length - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, ciphertext[..^TagSize], ciphertext[^TagSize..], plaintext);
        return plaintext;
    }

    public void Dispose()
    {
        _mlKem.Dispose();
        _x25519.Dispose();
    }

    internal static ECDiffieHellman ImportPublic(byte[] publicKey) =>
        ECDiffieHellman.Create(new ECParameters { Curve = X25519, Q = new ECPoint { X = publicKey, Y = new byte[X25519Size] } });

    /// <summary>X-Wing 的合併：SHA3-256(ss_M || ss_X || ct_X || pk_X || 標籤)。</summary>
    internal static byte[] Combine(byte[] mlKemShared, byte[] x25519Shared, byte[] x25519Ephemeral, byte[] x25519Public) =>
        SHA3_256.HashData([.. mlKemShared, .. x25519Shared, .. x25519Ephemeral, .. x25519Public, 0x5c, 0x2e, 0x2f, 0x2f, 0x5e, 0x5c]);

    /// <summary>RFC 9180 第 5.1 節的金鑰排程（mode_base，沒有 PSK），回傳序號 0 的金鑰與 nonce。</summary>
    internal static (byte[] Key, byte[] Nonce) Schedule(byte[] shared, ReadOnlySpan<byte> info)
    {
        byte[] context = [0x00, .. Extract([], "psk_id_hash", []), .. Extract([], "info_hash", info)];
        var secret = Extract(shared, "secret", []);
        return (Expand(secret, "key", context, 32), Expand(secret, "base_nonce", context, 12));

        static byte[] Extract(byte[] salt, string label, ReadOnlySpan<byte> ikm) =>
            HKDF.Extract(HashAlgorithmName.SHA256, [.. "HPKE-v1"u8, .. SuiteId, .. Encoding.ASCII.GetBytes(label), .. ikm], salt);

        static byte[] Expand(byte[] prk, string label, byte[] context, int length)
        {
            var size = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)length);
            return HKDF.Expand(HashAlgorithmName.SHA256, prk, length, [.. size, .. "HPKE-v1"u8, .. SuiteId, .. Encoding.ASCII.GetBytes(label), .. context]);
        }
    }

    /// <summary>
    /// 建立只有 SYSTEM、Administrators 與這個服務能讀的檔案。
    /// 不沿用資料夾的權限：安裝的使用者可以讀那個資料夾（為了拿存取金鑰），但不需要讀私鑰。
    /// </summary>
    private static void WritePrivateFile(string path, byte[] content)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[]
                 {
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     CurrentIdentity(),
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        using var stream = new FileInfo(path).Create(
            FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.WriteThrough, security);
        stream.Write(content);
    }

    /// <summary>以服務執行時是服務自己的 SID（NT SERVICE\…），LocalService 底下的其他服務沒有；主控台執行時是目前使用者。</summary>
    private static SecurityIdentifier CurrentIdentity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.Groups?.OfType<SecurityIdentifier>()
                   .FirstOrDefault(s => s.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal) && s.Value != "S-1-5-80-0")
               ?? identity.User!;
    }
}

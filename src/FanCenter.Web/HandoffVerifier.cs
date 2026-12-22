using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FanCenter.Web;

/// <summary>檢查結果。只用在記錄檔；對外一律是同一個失敗頁面。</summary>
public enum HandoffResult
{
    Ok,
    Origin,
    Token,
    Claims,
    Replay,
    Key,
}

/// <summary>
/// 檢查入口網站送來的 <c>v1.{kid}.{base64url(enc||ct)}</c>：來源、解密、內容、有沒有用過、存取金鑰。
/// 解出來的金鑰只在這裡比對，不會回傳。
/// </summary>
public sealed class HandoffVerifier
{
    private const int MaxTokenLength = 8192;
    private const int MinIdLength = 16;

    /// <summary>容許兩台主機的時鐘相差多少秒。</summary>
    private const long Skew = 60;

    /// <summary>有效期間最長幾秒。</summary>
    private const long MaxLifetime = 120;

    private readonly HandoffOptions _options;
    private readonly HandoffKey _key;
    private readonly Func<string?, bool> _checkAccessKey;
    private readonly long _started;
    private readonly byte[] _info;
    private readonly Dictionary<string, long> _used = [];
    private readonly Lock _gate = new();

    public HandoffVerifier(HandoffOptions options, HandoffKey key, Func<string?, bool> checkAccessKey, DateTimeOffset started)
    {
        _options = options;
        _key = key;
        _checkAccessKey = checkAccessKey;
        _started = started.ToUnixTimeSeconds();
        _info = Encoding.ASCII.GetBytes($"{options.Context}|{options.Audience}|{key.Kid}");
    }

    public HandoffResult Redeem(string? origin, string? token, DateTimeOffset now)
    {
        if (!string.Equals(origin, _options.Portal, StringComparison.Ordinal))
        {
            return HandoffResult.Origin;
        }

        JsonDocument document;
        try
        {
            document = Decrypt(token);
        }
        catch (Exception)
        {
            // 內容來自外部，被改過時丟的例外型別不固定（例如 X25519 的點不在曲線上是 PlatformNotSupportedException）
            return HandoffResult.Token;
        }

        using (document)
        {
            var time = now.ToUnixTimeSeconds();
            if (ReadClaims(document.RootElement, time) is not { } claims)
            {
                return HandoffResult.Claims;
            }

            lock (_gate)
            {
                foreach (var (id, until) in _used)
                {
                    if (until < time)
                    {
                        _used.Remove(id);
                    }
                }

                // 用過的紀錄只在記憶體裡。重新啟動前用過的，簽發時間最晚是啟動後 Skew 秒（時鐘誤差），所以這之前簽發的一律不收
                if (claims.IssuedAt <= _started + Skew || _used.ContainsKey(claims.Id))
                {
                    return HandoffResult.Replay;
                }

                // 金鑰正確才記下來：公鑰是公開的，任何人都能產生格式正確的內容，不能讓他們把紀錄塞滿
                if (!_checkAccessKey(claims.AccessKey))
                {
                    return HandoffResult.Key;
                }

                _used[claims.Id] = claims.ExpiresAt + Skew;
                return HandoffResult.Ok;
            }
        }
    }

    private JsonDocument Decrypt(string? token)
    {
        if (token is null || token.Length > MaxTokenLength
            || token.Split('.') is not ["v1", var kid, var body] || kid != _key.Kid)
        {
            throw new FormatException();
        }

        var plaintext = _key.Open(Base64Url.DecodeFromChars(body), _info);
        try
        {
            return JsonDocument.Parse(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(plaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private Claims? ReadClaims(JsonElement root, long now)
    {
        if (root.ValueKind != JsonValueKind.Object
            || Number(root, "v") != 1
            || Text(root, "iss") != _options.Portal
            || Text(root, "aud") != _options.Audience
            || Number(root, "iat") is not { } issued
            || Number(root, "exp") is not { } expires
            || Text(root, "jti") is not { Length: >= MinIdLength } id
            || Text(root, "key") is not { Length: > 0 } accessKey)
        {
            return null;
        }

        // Int128：數值是外部給的，相減不能溢位
        var lifetime = (Int128)expires - issued;
        return lifetime > 0 && lifetime <= MaxLifetime && (Int128)issued - Skew <= now && now <= (Int128)expires + Skew
            ? new Claims(issued, expires, id, accessKey)
            : null;
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private sealed record Claims(long IssuedAt, long ExpiresAt, string Id, string AccessKey);
}

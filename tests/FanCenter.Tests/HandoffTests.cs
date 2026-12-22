using System.Buffers.Text;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FanCenter.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FanCenter.Tests;

/// <summary>入口網站登入：HPKE 解密、內容檢查、重放、私鑰檔權限與 HTTP 端點。</summary>
public sealed class HandoffTests : IDisposable
{
    private const string Portal = "https://portal.example";
    private const string Audience = "https://status.example";
    private const string AccessKey = "TEST0-KEY00-ABCDE";

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly byte[] Secret = [.. Enumerable.Range(0, 96).Select(i => (byte)i)];

    private readonly string _directory = Directory.CreateTempSubdirectory("fancenter-handoff-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // ───────────── 解密 ─────────────

    /// <summary>由另一個實作（Python cryptography 50.0.1 的 HPKE）用同一把固定的測試金鑰加密。</summary>
    private const string VectorKid = "d99e4496af749b54";
    private const string VectorBody =
        "VdA-UfVtAOptLr-xB3Apf206WFFCpqUOvT57OjBgcxjtMRWL7REpMOuzoirKFwWOFdocu3SUcW5SKn_IzMcMuDPg1trZ39HkKQNkUZPI0OUr11wJKnj_-FQg" +
        "RoEwj2DAvP2ssA0KCFx4ED_hxvkkMXRaIQtaiaV5eAUCW5lIyJ2B4d3SgIDzL1ghOxopbXcUj0SPvJfk40aSEB1pB0gho2hGHODDa_XnJhYBTuLM-JQQvTMF" +
        "L42hSbaCk0t8yfH6XyxOppxtRjT-qjTtUB8T8JSXVLbPlig36isird9vdz5TmgpYpxWKw0AGHq7Wy-L4XSPtKm6Xlq53OUer5SFvV_XKaHMbGLE2WR4q2dZa" +
        "VjJIrLPZD5IsKFYY8N_NLklJDV7mYxOMfLy7Z749uCEQqaKw6HFbTOMVVtbZErCzaciNRXrxXSaI2jwhlPdKUWeENJiN929uGIXuYoCKnaO-fGe4_bagyav_" +
        "GjUn-KTUz4Rmp5bYzwL2an3N84IPSgOoGfnz-abv9AW_hj6T5nGHSyfEhaJ_QlCfEaUjFvDi4hWVqCuTw9x7b3ABqW5vuHsYN2yzMEmolPQ2_pYwGnGgHz-U" +
        "RTeLQXuNLGTq9DkNHqbAtMnM7cVyLG0TgVFdRCQ8NiiIPj9uQkakN_zwFpDxkk_l-Fr3ZllfQAvBQipLOW9JPdWkip9AXVKdWhtjSikmnNsCRMg8uM3I12G2" +
        "--sgWfEx1RAODb8asMr594-NzsCkghGyOzUR_pAyRLp0n4zncHnyIIaEPedpbs6hCJT7CJhbJ8iPBHM3NQe4IkgKZX22mD4KDyrTsUDbZTXoC1fbPfycslDX" +
        "yaYrZW02yDU39cnFMWuIgoOpHybNJ1OFMp-qsRWDXIyh6vj6uukN_ZeR_R4ZZi0nwlqoIeAD4v1bMPZMt33phbwdGV27db4gr7y1SzEov4_D2rvTH_HJUYg9" +
        "nz5y8Yyy9wlZulqjkg-puVnHNf54byNXo-I5-RhfoZvze_ndTH_c0JfJEo4nitkk-3n3Vz5qS_pSG3DdK1nXK3_fGYVUdIHtYKAxiTqOnB-6sPepH9WKXq1j" +
        "cb5chB1Z09wUetOMs9vV325vsButB4f8-JDX5mAE3VlftddZ1rQSaC_7YVfDXxKaIK5ERlpNg8yXLFHZiQmRoOLKviZ4QBf6weTKPdaX_8HWBvA039Mkn9Ze" +
        "bZ4s2_aNOpgm3tbDDTKHO79Oy9hnvf-7Y36ZbeqdOzXWYpSQFUeme7Foo5HyzTCGecgcvGH3qpgYjqgNWE7nvf5KlOPOBhg7W4XbBqVEFUBCE4vdOEhrGxCz" +
        "rbl8llVXv3K_kyFdlQfr0OX8SjeGD9a2gikXwit2NVq8eRJfa_QE3nd0Hbsow-W16OSMLDo6yw36d7Zh3V-oFIWEdTaAMF_o3-0RR1wAKgAspY-oL_rV83ql" +
        "jOEz5Glkb_nOqohutRy4cuwLDxcDHwphkez9WoTWxO8cG3v-vzWiR5I427mGQfqRauC2F7UTwI-Ou-EKn-qoGCW2hV7h1Md-vD9jWE9-r_LlpvTnfOkpNpQI" +
        "gOH4mfSrzkykW2FCpLQIFrLX6ccsrRDCV156SUuDZDno8IqGYsAM6kp3yGRw483e5oy2-gKdzndAb9G48ScWOFQH3izxwNkVR_t5aLZkGv0_0T5mjUnlmoOk" +
        "9PITbmh53tdio2dSq2K4YaM-o5cUHSrRGU8bQttJ4WF8AB_uYOp1GmAoHKF9pK6M-xlNVU4aHJ5x3wtGqWPL1AofCNns";

    [Fact]
    public void AcceptsTokenFromIndependentHpkeImplementation()
    {
        using var key = new HandoffKey(Secret);
        Assert.Equal(VectorKid, key.Kid);
        Assert.Equal(1216, key.PublicKey.Length);
        Assert.Equal(HandoffResult.Ok, Verifier(key).Redeem(Portal, $"v1.{VectorKid}.{VectorBody}", Now));
    }

    [Theory]
    [InlineData(10)]    // ML-KEM 密文
    [InlineData(1100)]  // X25519 公鑰：可能不在曲線上，例外型別和其他情況不同
    [InlineData(1101)]
    [InlineData(1102)]
    [InlineData(1103)]
    [InlineData(1125)]  // AES-GCM 密文
    [InlineData(-1)]    // 認證標籤
    public void RejectsTamperedToken(int index)
    {
        using var key = new HandoffKey(Secret);
        var body = Base64Url.DecodeFromChars(VectorBody);
        body[index < 0 ? body.Length + index : index] ^= 1;
        Assert.Equal(HandoffResult.Token, Verifier(key).Redeem(Portal, $"v1.{VectorKid}.{Base64Url.EncodeToString(body)}", Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1")]
    [InlineData("v1.d99e4496af749b54.")]
    [InlineData("v1.d99e4496af749b54.AAAA")]
    [InlineData("v1.d99e4496af749b54.***")]
    [InlineData("v2.d99e4496af749b54.@")]
    [InlineData("v1.0000000000000000.@")]
    [InlineData("v1.d99e4496af749b54.@.x")]
    public void RejectsMalformedToken(string? token)
    {
        using var key = new HandoffKey(Secret);
        Assert.Equal(HandoffResult.Token, Verifier(key).Redeem(Portal, token?.Replace("@", VectorBody), Now));
    }

    [Fact]
    public void RejectsTokenEncryptedForAnotherServiceOrContext()
    {
        using var key = new HandoffKey(Secret);
        Assert.Equal(HandoffResult.Token, Verifier(key).Redeem(Portal, Seal(key, Claims(), audience: "https://other.example"), Now));
        Assert.Equal(HandoffResult.Token, Verifier(key).Redeem(Portal, Seal(key, Claims(), context: "handoff-v2"), Now));
    }

    // ───────────── 內容檢查 ─────────────

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("https://portal.example/")]
    [InlineData("https://PORTAL.example")]
    [InlineData("http://portal.example")]
    [InlineData("https://portal.example.evil.example")]
    public void RejectsOtherOrigins(string? origin)
    {
        using var key = new HandoffKey(Secret);
        Assert.Equal(HandoffResult.Origin, Verifier(key).Redeem(origin, Seal(key, Claims()), Now));
    }

    public static TheoryData<string, object?> BadClaims => new()
    {
        { "v", 2 }, { "v", "1" }, { "v", null },
        { "iss", "https://evil.example" }, { "iss", null },
        { "aud", "https://other.example" }, { "aud", null },
        { "iat", "1800000000" }, { "iat", null }, { "iat", 1_800_000_000.5 }, { "iat", long.MinValue },
        { "exp", null }, { "exp", long.MaxValue },
        { "exp", 1_800_000_121L }, // 效期超過 120 秒
        { "exp", 1_800_000_000L }, // 效期是 0
        { "exp", 1_799_999_990L }, // exp 早於 iat
        { "jti", "short" }, { "jti", null }, { "jti", 1234567890123456L },
        { "key", "" }, { "key", null }, { "key", 5 },
    };

    [Theory]
    [MemberData(nameof(BadClaims))]
    public void RejectsBadClaims(string name, object? value)
    {
        using var key = new HandoffKey(Secret);
        var claims = Claims();
        claims[name] = value;
        Assert.Equal(HandoffResult.Claims, Verifier(key).Redeem(Portal, Seal(key, claims), Now));
        claims.Remove(name);
        Assert.Equal(HandoffResult.Claims, Verifier(key).Redeem(Portal, Seal(key, claims), Now));
    }

    [Theory]
    [InlineData(-61, HandoffResult.Claims)]
    [InlineData(-60, HandoffResult.Ok)]
    [InlineData(0, HandoffResult.Ok)]
    [InlineData(120, HandoffResult.Ok)]
    [InlineData(121, HandoffResult.Claims)]
    public void AllowsOneMinuteOfClockSkew(int offsetSeconds, HandoffResult expected)
    {
        using var key = new HandoffKey(Secret);
        Assert.Equal(expected, Verifier(key).Redeem(Portal, Seal(key, Claims()), Now.AddSeconds(offsetSeconds)));
    }

    // ───────────── 重放與金鑰 ─────────────

    [Fact]
    public void TokenWorksOnlyOnceWhileItIsValid()
    {
        using var key = new HandoffKey(Secret);
        var verifier = Verifier(key);
        var token = Seal(key, Claims());
        Assert.Equal(HandoffResult.Ok, verifier.Redeem(Portal, token, Now));
        Assert.Equal(HandoffResult.Replay, verifier.Redeem(Portal, token, Now.AddSeconds(1)));
        Assert.Equal(HandoffResult.Replay, verifier.Redeem(Portal, token, Now.AddSeconds(120)));
        Assert.Equal(HandoffResult.Claims, verifier.Redeem(Portal, token, Now.AddSeconds(121)));
        Assert.Equal(HandoffResult.Ok, verifier.Redeem(Portal, Seal(key, Claims(id: "another-id-0123456789")), Now));
    }

    /// <summary>同一份內容同時送出多次，只有一次能通過：檢查與記錄必須在同一個鎖裡。</summary>
    [Fact]
    public void ConcurrentUseOfSameTokenSucceedsOnce()
    {
        using var key = new HandoffKey(Secret);
        for (var round = 0; round < 20; round++)
        {
            // 比對金鑰時故意等一下，讓其他執行緒有機會搶在記錄之前通過檢查
            var verifier = new HandoffVerifier(
                new HandoffOptions { Portal = Portal, Audience = Audience }, key,
                k => { Thread.Sleep(5); return k == AccessKey; }, Now.AddHours(-1));
            var token = Seal(key, Claims());
            using var start = new Barrier(8);
            var results = new HandoffResult[8];
            var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
            {
                start.SignalAndWait();
                results[i] = verifier.Redeem(Portal, token, Now);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            Assert.Equal(1, results.Count(r => r == HandoffResult.Ok));
            Assert.Equal(7, results.Count(r => r == HandoffResult.Replay));
        }
    }

    /// <summary>用過的紀錄不存檔，所以重新啟動前可能用過的一律不收，包括入口網站的時鐘快了 60 秒的情況。</summary>
    [Theory]
    [InlineData(0, HandoffResult.Replay)]
    [InlineData(-60, HandoffResult.Replay)]
    [InlineData(-61, HandoffResult.Ok)]
    public void RejectsTokensThatMayHaveBeenUsedBeforeRestart(int startedOffsetSeconds, HandoffResult expected)
    {
        using var key = new HandoffKey(Secret);
        var verifier = Verifier(key, started: Now.AddSeconds(startedOffsetSeconds));
        Assert.Equal(expected, verifier.Redeem(Portal, Seal(key, Claims()), Now));
    }

    [Fact]
    public void RejectsWrongAccessKey()
    {
        using var key = new HandoffKey(Secret);
        Assert.Equal(HandoffResult.Key, Verifier(key).Redeem(Portal, Seal(key, Claims(accessKey: "WRONG-KEY")), Now));
    }

    // ───────────── 私鑰檔 ─────────────

    [Fact]
    public void KeyFileIsReusedAndNotReadableByOtherUsers()
    {
        var path = Path.Combine(_directory, "key.bin");
        string kid;
        using (var created = HandoffKey.LoadOrCreate(path))
        {
            kid = created.Kid;
        }

        using var loaded = HandoffKey.LoadOrCreate(path);
        Assert.Equal(kid, loaded.Kid);
        Assert.Equal(96, new FileInfo(path).Length);

        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);
        using var identity = WindowsIdentity.GetCurrent();
        string[] allowed = ["S-1-5-18", "S-1-5-32-544", identity.User!.Value];
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.Equal(allowed.Order(), rules.Select(r => r.IdentityReference.Value).Order());
    }

    [Fact]
    public void DamagedKeyFileIsNotOverwritten()
    {
        var path = Path.Combine(_directory, "key.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Throws<CryptographicException>(() => HandoffKey.LoadOrCreate(path));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
    }

    // ───────────── 設定 ─────────────

    [Theory]
    [InlineData("https://portal.example", "https://status.example", "/handoff", true)]
    [InlineData("http://127.0.0.1:9000", "http://127.0.0.1:8767", "/a/b", true)]
    [InlineData("https://portal.example/", "https://status.example", "/handoff", false)]
    [InlineData("http://portal.example", "https://status.example", "/handoff", false)]
    [InlineData("https://portal.example", null, "/handoff", false)]
    [InlineData("https://portal.example", "status.example", "/handoff", false)]
    [InlineData("https://portal.example", "https://status.example", "/", false)]
    [InlineData("https://portal.example", "https://status.example", "handoff", false)]
    [InlineData("https://portal.example", "https://status.example", "/{x}", false)]
    [InlineData("https://portal.example", "https://status.example", "/api/status", false)]
    public void ValidatesOptions(string? portal, string? audience, string path, bool valid)
    {
        var problem = new HandoffOptions { Portal = portal, Audience = audience, Path = path }.Validate();
        Assert.Equal(valid, problem is null);
    }

    // ───────────── HTTP 端點 ─────────────

    [Fact]
    public async Task EndpointDoesNotExistUnlessConfigured()
    {
        await using var server = await Server.StartAsync(_directory, new HandoffOptions());
        Assert.Equal(HttpStatusCode.NotFound, (await server.Client.GetAsync("/handoff")).StatusCode);
        Assert.False(File.Exists(Path.Combine(_directory, HandoffEndpoint.KeyFileName)));
    }

    [Fact]
    public async Task EndpointSignsInWithEncryptedAccessKey()
    {
        await using var server = await Server.StartAsync(_directory);
        var document = await server.Client.GetAsync("/handoff");
        Assert.Equal(HttpStatusCode.OK, document.StatusCode);
        Assert.Equal("application/json", document.Content.Headers.ContentType?.MediaType);
        Assert.True(document.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await document.Content.ReadAsStringAsync());
        Assert.Equal(["v", "suite", "kid", "public_key"], json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, json.RootElement.GetProperty("v").GetInt32());
        Assert.Equal(HandoffKey.Suite, json.RootElement.GetProperty("suite").GetString());

        // 只用公開的文件加密，和入口網站做的一樣
        var publicKey = Base64Url.DecodeFromChars(json.RootElement.GetProperty("public_key").GetString()!);
        var kid = json.RootElement.GetProperty("kid").GetString()!;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(publicKey))[..16], kid);

        var response = await server.PostAsync(Seal(publicKey, kid, Claims(accessKey: server.AccessKey, now: DateTimeOffset.UtcNow)));
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(AccessGuard.CookieName + "=", cookie);
        Assert.Contains("httponly", cookie);
        Assert.Contains("secure", cookie);
        Assert.Contains("samesite=lax", cookie);
        Assert.DoesNotContain(server.AccessKey, cookie);

        var session = cookie.Split(';')[0].Split('=', 2)[1];
        var now = DateTimeOffset.UtcNow;
        Assert.True(server.Guard.ValidateSession(session, now.AddHours(11.9)));
        Assert.False(server.Guard.ValidateSession(session, now.AddHours(12.1)));
    }

    [Fact]
    public async Task EndpointKeepsLongerExistingSession()
    {
        await using var server = await Server.StartAsync(_directory);
        using var key = HandoffKey.LoadOrCreate(Path.Combine(_directory, HandoffEndpoint.KeyFileName));
        var token = Seal(key, Claims(accessKey: server.AccessKey, now: DateTimeOffset.UtcNow));
        var response = await server.PostAsync(token, cookie: $"{AccessGuard.CookieName}={server.Guard.IssueSession(DateTimeOffset.UtcNow)}");
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task EndpointShowsSamePageForEveryFailure()
    {
        await using var server = await Server.StartAsync(_directory);
        using var key = HandoffKey.LoadOrCreate(Path.Combine(_directory, HandoffEndpoint.KeyFileName));
        string Valid() => Seal(key, Claims(accessKey: server.AccessKey, now: DateTimeOffset.UtcNow, id: Guid.NewGuid().ToString()));

        var used = Valid();
        Assert.Equal(HttpStatusCode.SeeOther, (await server.PostAsync(used)).StatusCode);
        HttpResponseMessage[] failures =
        [
            await server.PostAsync(used),
            await server.PostAsync(Valid(), origin: null),
            await server.PostAsync(Valid(), origin: "null"),
            await server.PostAsync(Valid(), origin: "https://evil.example"),
            await server.PostAsync("v1.x.y"),
            await server.PostAsync(new string('A', 20_000)), // 超過大小上限
            await server.PostAsync(Valid(), field: "other"),
            await server.PostAsync(Seal(key, Claims(accessKey: "WRONG-KEY", now: DateTimeOffset.UtcNow, id: Guid.NewGuid().ToString()))),
            await server.SendAsync(new StringContent($"{{\"handoff\":\"{Valid()}\"}}", Encoding.UTF8, "application/json"), Portal, null),
        ];

        var pages = new HashSet<string>();
        foreach (var failure in failures)
        {
            Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
            Assert.False(failure.Headers.Contains("Set-Cookie"));
            Assert.True(failure.Headers.CacheControl?.NoStore);
            Assert.Equal("text/html", failure.Content.Headers.ContentType?.MediaType);
            pages.Add(await failure.Content.ReadAsStringAsync());
        }

        Assert.Contains($"href=\"{Portal}/portal/\"", Assert.Single(pages));
    }

    [Fact]
    public async Task WrongKeysCountTowardsTheLoginLockout()
    {
        await using var server = await Server.StartAsync(_directory);
        using var key = HandoffKey.LoadOrCreate(Path.Combine(_directory, HandoffEndpoint.KeyFileName));
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            server.PostAsync(Seal(key, Claims(accessKey: "WRONG-KEY", now: DateTimeOffset.UtcNow, id: $"wrong-key-0123456789-{i}")))));
        Assert.True(server.Guard.IsLockedOut("127.0.0.1", DateTimeOffset.UtcNow));

        // 鎖定期間，正確的內容也不收
        var response = await server.PostAsync(Seal(key, Claims(accessKey: server.AccessKey, now: DateTimeOffset.UtcNow)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ───────────── 輔助 ─────────────

    private static HandoffVerifier Verifier(HandoffKey key, DateTimeOffset? started = null) =>
        new(new HandoffOptions { Portal = Portal, Audience = Audience }, key, k => k == AccessKey, started ?? Now.AddHours(-1));

    private static Dictionary<string, object?> Claims(string accessKey = AccessKey, string id = "0123456789abcdef", DateTimeOffset? now = null)
    {
        var issued = (now ?? Now).ToUnixTimeSeconds();
        return new()
        {
            ["v"] = 1, ["iss"] = Portal, ["aud"] = Audience, ["iat"] = issued, ["exp"] = issued + 60, ["jti"] = id, ["key"] = accessKey, ["extra"] = "ignored",
        };
    }

    private static string Seal(HandoffKey key, Dictionary<string, object?> claims, string audience = Audience, string context = "handoff-v1") =>
        Seal(key.PublicKey, key.Kid, claims, audience, context);

    /// <summary>傳送端：只需要公鑰。金鑰排程和解密端共用，正確性由上面 Python 產生的向量確認。</summary>
    private static string Seal(byte[] publicKey, string kid, Dictionary<string, object?> claims, string audience = Audience, string context = "handoff-v1")
    {
        using var mlKem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, publicKey.AsSpan(0, 1184));
        mlKem.Encapsulate(out var mlKemCiphertext, out var mlKemShared);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.CreateFromFriendlyName("curve25519"));
        using var peer = HandoffKey.ImportPublic(publicKey[1184..]);
        var ephemeralPublic = ephemeral.ExportParameters(false).Q.X!;
        var shared = HandoffKey.Combine(mlKemShared, ephemeral.DeriveRawSecretAgreement(peer.PublicKey), ephemeralPublic, publicKey[1184..]);
        var (key, nonce) = HandoffKey.Schedule(shared, Encoding.ASCII.GetBytes($"{context}|{audience}|{kid}"));

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(claims);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return $"v1.{kid}.{Base64Url.EncodeToString([.. mlKemCiphertext, .. ephemeralPublic, .. ciphertext, .. tag])}";
    }

    /// <summary>只有這個端點的網頁伺服器，綁在 127.0.0.1 的隨機連接埠。</summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Server(WebApplication app, AccessGuard guard, string accessKey)
        {
            _app = app;
            Guard = guard;
            AccessKey = accessKey;
            Client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        }

        public AccessGuard Guard { get; }

        public string AccessKey { get; }

        public HttpClient Client { get; }

        public static async Task<Server> StartAsync(string directory, HandoffOptions? handoff = null)
        {
            var options = new WebOptions
            {
                DataDirectory = directory,
                Handoff = handoff ?? new HandoffOptions { Portal = Portal, Audience = Audience, PortalPage = "/portal/" },
            };
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
            builder.Services.AddRoutingCore();
            var app = builder.Build();
            app.UseRouting();
            var guard = new AccessGuard(options, NullLogger<AccessGuard>.Instance);
            app.MapHandoff(options, guard, started: DateTimeOffset.UtcNow.AddHours(-1));
            app.UseEndpoints(_ => { });
            await app.StartAsync();
            return new Server(app, guard, File.ReadAllText(guard.KeyPath).Trim());
        }

        public Task<HttpResponseMessage> PostAsync(string token, string? origin = Portal, string? cookie = null, string field = "handoff") =>
            SendAsync(new FormUrlEncodedContent([new(field, token)]), origin, cookie);

        public Task<HttpResponseMessage> SendAsync(HttpContent content, string? origin, string? cookie)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/handoff") { Content = content };
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            if (cookie is not null)
            {
                request.Headers.Add("Cookie", cookie);
            }

            return Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }
}

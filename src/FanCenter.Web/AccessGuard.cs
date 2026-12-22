using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace FanCenter.Web;

/// <summary>
/// 存取驗證：一把存取金鑰（存在資料夾的 <c>access-key.txt</c>，第一次啟動自動產生）。
/// <list type="bullet">
/// <item>瀏覽器：輸入金鑰登入後取得簽章 Cookie（HttpOnly、Secure、SameSite=Lax），有效期內不必再輸入。換金鑰後所有登入立即失效。</item>
/// <item>程式：<c>Authorization: Bearer 金鑰</c>。</item>
/// <item>入口網站：帶入加密的存取金鑰，取得效期較短的同一種 Cookie（<see cref="HandoffEndpoint"/>，要設定才啟用）。</item>
/// <item>登入失敗：每個用戶端位址 15 分鐘內最多 10 次，超過就暫時拒絕。</item>
/// </list>
/// </summary>
public sealed class AccessGuard
{
    public const string CookieName = "fcw_session";

    /// <summary>Crockford Base32（不含 I、L、O、U，避免看錯）。</summary>
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private const int MaxFailures = 10;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    private readonly byte[] _key;
    private readonly byte[] _signingKey;
    private readonly WebOptions _options;
    private readonly ConcurrentDictionary<string, Failures> _failures = new();

    public AccessGuard(WebOptions options, ILogger<AccessGuard> log)
    {
        _options = options;
        KeyPath = Path.Combine(options.DataDirectory, "access-key.txt");
        var normalized = File.Exists(KeyPath) ? Normalize(File.ReadAllText(KeyPath)) : string.Empty;
        if (normalized.Length < 16)
        {
            Directory.CreateDirectory(options.DataDirectory);
            var key = Generate();
            File.WriteAllText(KeyPath, key + Environment.NewLine, Encoding.ASCII);
            normalized = Normalize(key);
            log.LogWarning("已產生新的存取金鑰：{Path}", KeyPath);
        }

        _key = Encoding.ASCII.GetBytes(normalized);
        _signingKey = SHA256.HashData(Encoding.ASCII.GetBytes("fancenter-web/session/v1|" + normalized));
    }

    public string KeyPath { get; }

    public TimeSpan SessionLifetime => TimeSpan.FromDays(Math.Clamp(_options.SessionDays, 1, 365));

    /// <summary>產生 25 字元（125 位元）的金鑰，每 5 個字元一組，例如 <c>7KQ2M-9XAZT-…</c>。</summary>
    public static string Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(25);
        var chars = new StringBuilder(29);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0 && i % 5 == 0)
            {
                chars.Append('-');
            }

            chars.Append(Alphabet[bytes[i] & 31]);
        }

        return chars.ToString();
    }

    /// <summary>忽略大小寫、空白與連字號；O 視為 0，I、L 視為 1（Crockford 規則）。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            if (!char.IsAsciiLetterOrDigit(raw))
            {
                continue;
            }

            var c = char.ToUpperInvariant(raw);
            sb.Append(c switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                _ => c,
            });
        }

        return sb.ToString();
    }

    public bool CheckKey(string? candidate) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Normalize(candidate)), _key);

    /// <param name="lifetime">有效時間；null 時用設定的天數。</param>
    public string IssueSession(DateTimeOffset now, TimeSpan? lifetime = null)
    {
        var expires = now.Add(lifetime ?? SessionLifetime).ToUnixTimeSeconds();
        return $"{expires}.{Sign(expires)}";
    }

    public bool ValidateSession(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            return false;
        }

        var dot = token.IndexOf('.');
        if (dot <= 0 || !long.TryParse(token.AsSpan(0, dot), out var expires) || expires < now.ToUnixTimeSeconds())
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token[(dot + 1)..]), Encoding.ASCII.GetBytes(Sign(expires)));
    }

    public bool IsAuthorized(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return CheckKey(header["Bearer ".Length..]);
        }

        return ValidateSession(context.Request.Cookies[CookieName], DateTimeOffset.UtcNow);
    }

    public CookieOptions SessionCookie(DateTimeOffset now, TimeSpan? lifetime = null) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        Expires = now.Add(lifetime ?? SessionLifetime),
        IsEssential = true,
    };

    /// <summary>用戶端位址：連線來自本機（反向代理）時採用代理傳來的原始位址。</summary>
    public string ClientAddress(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (_options.TrustProxyHeaders && remote is not null && IPAddress.IsLoopback(remote))
        {
            var cf = context.Request.Headers["CF-Connecting-IP"].ToString();
            if (!string.IsNullOrWhiteSpace(cf))
            {
                return cf.Trim();
            }

            var forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(forwarded))
            {
                return forwarded.Split(',')[0].Trim();
            }
        }

        return remote?.ToString() ?? "unknown";
    }

    /// <summary>
    /// 經由本機反向代理連入時，訪客實際使用的協定（<c>http</c>／<c>https</c>）；不是經由代理或無法判斷時為 null。
    /// 依序看 <c>X-Forwarded-Proto</c> 與 Cloudflare 的 <c>CF-Visitor</c>。
    /// </summary>
    public string? ForwardedScheme(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (!_options.TrustProxyHeaders || remote is null || !IPAddress.IsLoopback(remote))
        {
            return null;
        }

        var proto = context.Request.Headers["X-Forwarded-Proto"].ToString();
        if (!string.IsNullOrWhiteSpace(proto))
        {
            return proto.Split(',')[0].Trim().ToLowerInvariant();
        }

        var visitor = context.Request.Headers["CF-Visitor"].ToString().Replace(" ", string.Empty);
        if (visitor.Contains("\"scheme\":\"https\"", StringComparison.OrdinalIgnoreCase))
        {
            return "https";
        }

        return visitor.Contains("\"scheme\":\"http\"", StringComparison.OrdinalIgnoreCase) ? "http" : null;
    }

    public bool IsLockedOut(string client, DateTimeOffset now) =>
        _failures.TryGetValue(client, out var f) && now - f.Since < FailureWindow && f.Count >= MaxFailures;

    public void RecordFailure(string client, DateTimeOffset now)
    {
        _failures.AddOrUpdate(
            client,
            _ => new Failures(now, 1),
            (_, f) => now - f.Since >= FailureWindow ? new Failures(now, 1) : f with { Count = f.Count + 1 });
        if (_failures.Count > 1000)
        {
            foreach (var (key, f) in _failures)
            {
                if (now - f.Since >= FailureWindow)
                {
                    _failures.TryRemove(key, out _);
                }
            }
        }
    }

    public void RecordSuccess(string client) => _failures.TryRemove(client, out _);

    private string Sign(long expires) =>
        Convert.ToBase64String(HMACSHA256.HashData(_signingKey, Encoding.ASCII.GetBytes("v1." + expires)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record Failures(DateTimeOffset Since, int Count);
}

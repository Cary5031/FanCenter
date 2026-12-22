namespace FanCenter.Web;

/// <summary>
/// 入口網站登入：使用者在另一個網站（入口網站）按下連結，由它把加密過的存取金鑰交給這個服務，瀏覽器不必再輸入金鑰。
/// 設定在資料夾的 <c>settings.json</c>（<c>Web:Handoff</c> 區段）。沒有設定就不啟用，端點也不存在。
/// 網址、路徑與協定字串都由設定決定，要和入口網站約定的相同。
/// </summary>
public sealed class HandoffOptions
{
    /// <summary>入口網站的來源（scheme://host[:port]，結尾沒有斜線）。必須和瀏覽器送出的 Origin 標頭完全相同。</summary>
    public string? Portal { get; set; }

    /// <summary>這個服務對外的來源。寫在設定裡，不從 Host 標頭推算，避免接受原本要給別的服務的內容。</summary>
    public string? Audience { get; set; }

    /// <summary>端點路徑：GET 取得公鑰，POST 登入。</summary>
    public string Path { get; set; } = "/handoff";

    /// <summary>HPKE info 的開頭，完整內容是 <c>{Context}|{Audience}|{kid}</c>。</summary>
    public string Context { get; set; } = "handoff-v1";

    /// <summary>登入失敗的頁面要連回入口網站的哪個路徑。</summary>
    public string PortalPage { get; set; } = "/";

    /// <summary>從入口網站登入後的有效時間（小時）。</summary>
    public double SessionHours { get; set; } = 12;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Portal) || !string.IsNullOrWhiteSpace(Audience);

    public TimeSpan SessionLifetime => TimeSpan.FromHours(Math.Clamp(SessionHours, 0.1, 24));

    /// <summary>檢查設定；有問題時回傳說明，沒問題回傳 null。</summary>
    public string? Validate()
    {
        if (!IsOrigin(Portal))
        {
            return "Portal 要是 https://主機名稱（沒有路徑，結尾沒有斜線）";
        }

        if (!IsOrigin(Audience))
        {
            return "Audience 要是 https://主機名稱（沒有路徑，結尾沒有斜線）";
        }

        if (!IsPath(Path) || Path.Length < 2 || Path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            return "Path 要以 / 開頭，只能有英數字和 / - _ .，而且不能在 /api/ 底下";
        }

        if (!IsPath(PortalPage))
        {
            return "PortalPage 要以 / 開頭，只能有英數字和 / - _ .";
        }

        return string.IsNullOrEmpty(Context) || !Context.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? "Context 只能有英數字和 - _ ."
            : null;
    }

    /// <summary>https 的來源；本機測試時也接受 http://127.0.0.1:連接埠。</summary>
    private static bool IsOrigin(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        && uri.GetLeftPart(UriPartial.Authority) == text;

    private static bool IsPath(string? text) =>
        text is ['/', ..] && !text.StartsWith("//", StringComparison.Ordinal)
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.');
}

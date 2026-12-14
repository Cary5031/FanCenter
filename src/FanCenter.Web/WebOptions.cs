namespace FanCenter.Web;

/// <summary>狀態網頁的設定（appsettings.json 的 <c>Web</c> 區段，或命令列 <c>--Web:Port=8766</c>）。</summary>
public sealed class WebOptions
{
    public const string Section = "Web";

    /// <summary>網頁服務的連接埠。只綁定 127.0.0.1，對外由 Cloudflare Tunnel 等反向代理轉入。</summary>
    public int Port { get; set; } = 8766;

    /// <summary>FanCenter 本機狀態 API 的網址（FanCenter 設定頁「提供本機狀態 API」）。</summary>
    public string FanCenterUrl { get; set; } = "http://127.0.0.1:8765/api/status";

    /// <summary>讀取 FanCenter 的間隔（秒）。</summary>
    public double PollSeconds { get; set; } = 2;

    /// <summary>存取金鑰與歷史資料的資料夾。</summary>
    public string DataDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanCenter", "Web");

    /// <summary>登入後幾天內不用再輸入金鑰。</summary>
    public int SessionDays { get; set; } = 30;

    /// <summary>頁面標題；空白時用電腦名稱。</summary>
    public string? Title { get; set; }

    /// <summary>
    /// 連線來自本機（反向代理）時，採用 <c>CF-Connecting-IP</c>／<c>X-Forwarded-For</c> 標頭作為用戶端位址（登入失敗次數限制用）。
    /// </summary>
    public bool TrustProxyHeaders { get; set; } = true;

    public TimeSpan PollInterval => TimeSpan.FromSeconds(Math.Clamp(PollSeconds, 1, 60));
}

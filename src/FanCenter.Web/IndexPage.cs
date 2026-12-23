using System.Security.Cryptography;
using System.Text;

namespace FanCenter.Web;

/// <summary>
/// 首頁：在 index.html 引用的腳本與樣式後面加上內容雜湊（<c>?v=…</c>）。
/// Cloudflare 會把 .js／.css 的瀏覽器快取改成 4 小時（不理會伺服器的 no-cache），
/// 不加版本的話，更新後瀏覽器可能拿新的 HTML 配舊的腳本。HTML 本身仍是 no-cache，每次都會拿到新的雜湊。
/// </summary>
internal static class IndexPage
{
    private static readonly string[] Assets = ["app.js", "app.css", "theme.js", "theme-night.css"];

    /// <summary>讀取並改寫 index.html；找不到（例如從 <c>dotnet build</c> 的輸出執行）時回傳 null，交給靜態檔案處理。</summary>
    public static byte[]? Load(string? webRoot)
    {
        if (string.IsNullOrEmpty(webRoot))
        {
            return null;
        }

        var path = Path.Combine(webRoot, "index.html");
        if (!File.Exists(path))
        {
            return null;
        }

        var html = File.ReadAllText(path, Encoding.UTF8);
        foreach (var asset in Assets)
        {
            var file = Path.Combine(webRoot, asset);
            if (File.Exists(file))
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))[..12];
                html = html.Replace($"\"{asset}\"", $"\"{asset}?v={hash}\"", StringComparison.Ordinal);
            }
        }

        return Encoding.UTF8.GetBytes(html);
    }
}

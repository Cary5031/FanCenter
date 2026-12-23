using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using FanCenter.Web;

namespace FanCenter.Tests;

/// <summary>首頁引用的腳本與樣式都要帶內容雜湊，否則經 Cloudflare 會被瀏覽器快取 4 小時。</summary>
public class IndexPageTests
{
    private static string WebRoot([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "src", "FanCenter.Web", "wwwroot"));

    [Fact]
    public void 首頁引用的每個腳本與樣式都有內容雜湊()
    {
        var html = Encoding.UTF8.GetString(IndexPage.Load(WebRoot())!);
        var assets = Regex.Matches(html, "(?:src|href)=\"([^\"]+\\.(?:js|css)[^\"]*)\"").Select(m => m.Groups[1].Value).ToList();

        Assert.NotEmpty(assets);
        Assert.All(assets, a => Assert.Matches(@"^[\w-]+\.(js|css)\?v=[0-9a-f]{12}$", a));
    }

    [Fact]
    public void 每個風格的樣式檔都有引用而且選擇器相符()
    {
        var root = WebRoot();
        var html = File.ReadAllText(Path.Combine(root, "index.html"));
        var ids = Regex.Matches(File.ReadAllText(Path.Combine(root, "theme.js")), @"\{ id: '(\w+)'").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal("hud", ids[0]); // 預設風格寫在 app.css
        Assert.All(ids.Skip(1), id =>
        {
            Assert.Contains($"href=\"theme-{id}.css\"", html);
            Assert.Contains($":root[data-theme=\"{id}\"]", File.ReadAllText(Path.Combine(root, $"theme-{id}.css")));
        });
    }
}

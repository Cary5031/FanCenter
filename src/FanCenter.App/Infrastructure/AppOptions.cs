using System.Globalization;

namespace FanCenter.App.Infrastructure;

/// <summary>
/// 命令列參數：
/// <c>--simulate</c> 模擬硬體、<c>--timescale 20</c> 模擬加速、<c>--sim-offset 秒</c> 從腳本某處開始、
/// <c>--minimized</c> 啟動到系統匣、<c>--screenshot 路徑 --page overview|fans|power|sensors|settings|all --delay 秒</c> 自動截圖後結束、
/// <c>--exit</c> 通知執行中的 FanCenter 正常結束（交還風扇、還原設定）、
/// <c>--wait-pid 行程編號</c> 等該行程結束後再啟動（重新啟動用）。
/// </summary>
public sealed class AppOptions
{
    public bool Simulate { get; private init; }

    /// <summary>要求執行中的實例正常結束，本身不啟動。</summary>
    public bool Exit { get; private init; }

    /// <summary>重新啟動用：先等這個行程結束再啟動（<c>--wait-pid 行程編號</c>）。</summary>
    public int? WaitPid { get; private init; }

    public double TimeScale { get; private init; } = 1;

    public double SimOffset { get; private init; }

    public bool Minimized { get; private init; }

    public string? ScreenshotPath { get; private init; }

    public string Page { get; private init; } = "overview";

    public double ScreenshotDelay { get; private init; } = 6;

    public int Width { get; private init; } = 1440;

    public int Height { get; private init; } = 900;

    /// <summary>風扇頁預設選取名稱包含此字串的風扇（截圖用）。</summary>
    public string? SelectFan { get; private init; }

    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        string? Next(ref int i) => i + 1 < args.Count ? args[++i] : null;
        static double Number(string? s, double fallback) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

        bool simulate = false, minimized = false, exit = false;
        double timeScale = 1, offset = 0, delay = 6;
        string? screenshot = null, fan = null;
        int? waitPid = null;
        var page = "overview";
        int width = 1440, height = 900;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--simulate":
                case "--sim":
                    simulate = true;
                    break;
                case "--timescale":
                    timeScale = Math.Clamp(Number(Next(ref i), 1), 0.1, 200);
                    break;
                case "--sim-offset":
                    offset = Math.Max(0, Number(Next(ref i), 0));
                    break;
                case "--minimized":
                    minimized = true;
                    break;
                case "--exit":
                    exit = true;
                    break;
                case "--wait-pid":
                    waitPid = int.TryParse(Next(ref i), out var pid) ? pid : null;
                    break;
                case "--screenshot":
                    screenshot = Next(ref i);
                    break;
                case "--page":
                    page = (Next(ref i) ?? page).ToLowerInvariant();
                    break;
                case "--delay":
                    delay = Math.Clamp(Number(Next(ref i), 6), 0.5, 600);
                    break;
                case "--fan":
                    fan = Next(ref i);
                    break;
                case "--size":
                {
                    var parts = (Next(ref i) ?? string.Empty).Split('x', 'X');
                    if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                    {
                        width = Math.Clamp(w, 800, 4000);
                        height = Math.Clamp(h, 600, 3000);
                    }

                    break;
                }
            }
        }

        return new AppOptions
        {
            Simulate = simulate,
            Exit = exit,
            WaitPid = waitPid,
            TimeScale = simulate ? timeScale : 1,
            SimOffset = offset,
            Minimized = minimized && screenshot is null,
            ScreenshotPath = screenshot,
            Page = page,
            ScreenshotDelay = delay,
            Width = width,
            Height = height,
            SelectFan = fan,
        };
    }
}

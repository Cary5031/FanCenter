using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FanCenter.App.Controls;
using FanCenter.App.Infrastructure;
using FanCenter.Core.Config;
using FanCenter.Core.Engine;

namespace FanCenter.App.ViewModels;

public enum AppPage
{
    Overview,
    Fans,
    Power,
    Sensors,
    Settings,
}

/// <summary>主視窗：頁面切換、狀態列；定時讀取引擎快照分派給各頁面。</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _timer;
    private readonly IPage[] _pages;
    private long _lastSequence = -1;
    private int _layoutVersion = int.MinValue;
    private double _tickAverage = -1;

    [ObservableProperty]
    private AppPage _page = AppPage.Overview;

    [ObservableProperty]
    private string _hardwareText = string.Empty;

    [ObservableProperty]
    private Tone _hardwareTone = Tone.Cyan;

    [ObservableProperty]
    private string _phaseText = string.Empty;

    [ObservableProperty]
    private string _loopText = string.Empty;

    [ObservableProperty]
    private bool _smartActive;

    [ObservableProperty]
    private string _smartText = "智慧控溫 未啟用";

    [ObservableProperty]
    private int _alertCount;

    [ObservableProperty]
    private Tone _alertTone = Tone.Mute;

    [ObservableProperty]
    private string _clockText = string.Empty;

    [ObservableProperty]
    private bool _isReady;

    public MainViewModel(AppHost host, AppOptions options)
    {
        _host = host;
        Overview = new OverviewViewModel(host);
        Fans = new FansViewModel(host) { PreferredFan = options.SelectFan };
        Power = new PowerViewModel(host);
        Sensors = new SensorsViewModel(host);
        Settings = new SettingsViewModel(host);
        _pages = new IPage[] { Overview, Fans, Power, Sensors, Settings };
        HardwareText = host.Simulated ? $"模擬硬體 ×{host.TimeScale:0.#}" : "實體硬體";
        HardwareTone = host.Simulated ? Tone.Violet : Tone.Cyan;

        host.ConfigApplied += OnConfigApplied;
        host.LayoutChanged += _ => Refresh();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    public OverviewViewModel Overview { get; }

    public FansViewModel Fans { get; }

    public PowerViewModel Power { get; }

    public SensorsViewModel Sensors { get; }

    public SettingsViewModel Settings { get; }

    public bool Simulated => _host.Simulated;

    public object CurrentPage => Page switch
    {
        AppPage.Fans => Fans,
        AppPage.Power => Power,
        AppPage.Sensors => Sensors,
        AppPage.Settings => Settings,
        _ => Overview,
    };

    public string PageTitle => Page switch
    {
        AppPage.Fans => "風扇控制",
        AppPage.Power => "功耗管理",
        AppPage.Sensors => "感測器",
        AppPage.Settings => "設定",
        _ => "系統總覽",
    };

    public string PageSubtitle => Page switch
    {
        AppPage.Fans => "控制模式、轉速範圍、溫度曲線與智慧控溫條件",
        AppPage.Power => "功耗上限與效能模式（依裝置支援程度）",
        AppPage.Sensors => "所有偵測到的感測器即時數值與最小／最大值",
        AppPage.Settings => "控制週期、熱模型學習、啟動行為與資料",
        _ => "以 GPU 熱點與記憶體接面為核心的預測式智慧控溫",
    };

    public string PageCode => Page switch
    {
        AppPage.Fans => "SYS // FAN-CTRL",
        AppPage.Power => "SYS // PWR-MGMT",
        AppPage.Sensors => "SYS // TELEMETRY",
        AppPage.Settings => "SYS // CONFIG",
        _ => "SYS // OVERVIEW",
    };

    /// <summary>每次處理完快照後觸發（系統匣提示用）。</summary>
    public event Action<EngineSnapshot>? Refreshed;

    partial void OnPageChanged(AppPage value)
    {
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(PageCode));
        _lastSequence = -1; // 立即更新新頁面
        Refresh();
    }

    public void Refresh()
    {
        var snapshot = _host.Engine.LastSnapshot;
        if (snapshot is null)
        {
            return;
        }

        var layout = _host.Engine.Layout;
        if (layout.Version != _layoutVersion)
        {
            _layoutVersion = layout.Version;
            var config = _host.Engine.Config;
            foreach (var page in _pages)
            {
                page.Rebuild(layout, config);
            }

            _lastSequence = -1;
        }

        if (snapshot.Sequence == _lastSequence)
        {
            return;
        }

        _lastSequence = snapshot.Sequence;
        foreach (var page in _pages)
        {
            page.Update(snapshot);
        }

        UpdateStatus(snapshot);
        IsReady = true;
        Refreshed?.Invoke(snapshot);
    }

    private void UpdateStatus(EngineSnapshot snapshot)
    {
        var config = _host.Engine.Config;
        PhaseText = snapshot.SimulationPhase is { } phase ? $"負載：{phase}" : string.Empty;

        // 每週期耗時（多半是讀感測器）：慢速元件隔週期讀取，單次值會跳動，顯示平滑平均
        _tickAverage = _tickAverage < 0 ? snapshot.TickMilliseconds : (_tickAverage * 0.85) + (snapshot.TickMilliseconds * 0.15);
        var tickFormat = _tickAverage < 10 ? "0.0" : "0";
        LoopText = $"週期 {config.PollIntervalMs / 1000.0:0.0#} s · 平均耗時 {_tickAverage.ToString(tickFormat, Ui.Inv)} ms";
        ClockText = (_host.Simulated ? snapshot.TimeUtc.ToLocalTime() : DateTime.Now).ToString("HH:mm:ss", Ui.Inv);
        var smartFans = snapshot.Fans.Count(f => f.Mode == FanControlMode.Smart && f.Controlled);
        SmartActive = smartFans > 0;
        SmartText = SmartActive ? $"智慧控溫 · {smartFans} 個風扇" : "智慧控溫 未啟用";
        AlertCount = snapshot.Alerts.Count;
        AlertTone = snapshot.Alerts.Count == 0 ? Tone.Mute : Ui.SeverityTone(snapshot.Alerts.Max(a => a.Severity));
    }

    private void OnConfigApplied(AppConfig config, bool reload)
    {
        foreach (var page in _pages)
        {
            page.ApplyConfig(config, reload);
        }
    }
}

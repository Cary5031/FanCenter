using System.IO;
using System.Reflection;
using System.Windows.Threading;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;

namespace FanCenter.App.Infrastructure;

/// <summary>
/// 應用程式主體：設定檔、記錄、還原記錄、硬體、控制引擎與歷史資料。
/// UI 只透過這裡修改設定（<see cref="Mutate"/>），並在 UI 執行緒收到事件。
/// </summary>
public sealed class AppHost : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly HardwareHub _hub;
    private readonly Timer _saveTimer;
    private readonly object _saveGate = new();
    private AppConfig? _pendingSave;
    private bool _disposed;

    // 只在引擎執行緒存取：標記「這次設定變更來自 UI 的 Mutate」
    private bool _fromUi;
    private bool _uiReload;

    public AppHost(AppOptions options, Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        Simulated = options.Simulate;
        TimeScale = options.TimeScale;
        var directory = Simulated ? Path.Combine(ConfigStore.DefaultDirectory, "simulation") : ConfigStore.DefaultDirectory;
        Store = new ConfigStore(directory);
        var firstRun = !File.Exists(Store.ConfigPath);
        Log = new AppLog(Store.LogDirectory, LogLevel.Info);
        var config = Store.Load();
        var journal = new RecoveryJournal(Store.RecoveryPath);
        Models = new ModelStore(Store.ModelsPath);
        var providers = Simulated
            ? ProviderFactory.CreateSimulated(options.SimOffset)
            : ProviderFactory.CreateReal(Log, journal, config, Store.PowerRailsPath, upsEventsPath: Store.UpsEventsPath);
        _hub = new HardwareHub(providers, Log);
        Engine = new ControlEngine(_hub, config, Models, journal, Log) { TimeScale = Simulated ? options.TimeScale : 1 };
        Engine.SnapshotReady += History.Record;
        Engine.ConfigChanged += OnEngineConfigChanged;
        Engine.LayoutChanged += layout => _dispatcher.BeginInvoke(() => LayoutChanged?.Invoke(layout));
        _saveTimer = new Timer(_ => FlushSave(), null, Timeout.Infinite, Timeout.Infinite);
        StatusApi = new StatusApi(Engine, Log, new StatusAppInfo(AppVersion, StartedUtc(), Simulated));

        if (Simulated && firstRun)
        {
            // 模擬模式第一次啟動：直接展示智慧控溫＋智慧功耗調節
            Engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: true));
        }

        Log.Info(Simulated ? $"FanCenter 啟動（模擬硬體，時間倍率 ×{TimeScale:0.#}）" : "FanCenter 啟動");
    }

    public bool Simulated { get; }

    public double TimeScale { get; }

    public ConfigStore Store { get; }

    public AppLog Log { get; }

    public ModelStore Models { get; }

    public ControlEngine Engine { get; }

    public HistoryBuffer History { get; } = new();

    /// <summary>本機狀態 API（設定開啟時才提供）。</summary>
    public StatusApi StatusApi { get; }

    /// <summary>完整版本字串（含建置的 commit），例如 <c>1.5.0+41d9c1a…</c>。</summary>
    public static string AppVersion { get; } =
        typeof(AppHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppHost).Assembly.GetName().Version?.ToString(3)
        ?? "?";

    /// <summary>引擎採用新設定（UI 執行緒）。第二個參數：是否需要重新載入編輯中的畫面。</summary>
    public event Action<AppConfig, bool>? ConfigApplied;

    /// <summary>硬體結構改變（UI 執行緒）。</summary>
    public event Action<HardwareLayout>? LayoutChanged;

    public void Start()
    {
        Engine.Start();
        ApplyStatusApi();
    }

    private static DateTime StartedUtc()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime();
    }

    /// <summary>
    /// 不在引擎或 UI 執行緒開關連接埠。執行時才讀引擎最新發佈的設定：連續快速切換時，
    /// 排隊的工作即使順序顛倒，最後一個執行的也會套用最新狀態。
    /// </summary>
    private void ApplyStatusApi() =>
        ThreadPool.QueueUserWorkItem(_ => StatusApi.Refresh());

    /// <summary>
    /// 在引擎執行緒修改設定。<paramref name="reload"/>＝true 代表這是整批變更（例如切換設定檔），
    /// 完成後各頁面要依新設定重新載入；一般的單一欄位編輯不重新載入，避免拖曳滑桿時畫面回跳。
    /// </summary>
    public void Mutate(Action<AppConfig, HardwareRegistry> mutate, bool reload = false) =>
        Engine.UpdateConfig((config, registry) =>
        {
            mutate(config, registry);
            _fromUi = true;
            _uiReload = reload;
        });

    private void OnEngineConfigChanged(AppConfig copy)
    {
        var reload = !_fromUi || _uiReload;
        _fromUi = false;
        _uiReload = false;
        lock (_saveGate)
        {
            _pendingSave = copy;
        }

        _saveTimer.Change(800, Timeout.Infinite);
        ApplyStatusApi();
        _dispatcher.BeginInvoke(() => ConfigApplied?.Invoke(copy, reload));
    }

    private void FlushSave()
    {
        AppConfig? config;
        lock (_saveGate)
        {
            config = _pendingSave;
            _pendingSave = null;
        }

        if (config is null)
        {
            return;
        }

        try
        {
            Store.Save(config);
        }
        catch (Exception ex)
        {
            Log.Warn("儲存設定失敗", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StatusApi.Dispose();
        try
        {
            // 停止引擎：交還風扇、還原功耗設定、儲存學習資料
            Engine.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("停止控制引擎時發生錯誤", ex);
        }

        _saveTimer.Dispose();
        FlushSave();
        try
        {
            _hub.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("關閉硬體時發生錯誤", ex);
        }

        Log.Info("FanCenter 已結束");
        Log.Dispose();
    }
}

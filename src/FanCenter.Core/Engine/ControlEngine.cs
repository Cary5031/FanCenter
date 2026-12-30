using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Lhm;
using FanCenter.Core.Hardware.Msi;
using FanCenter.Core.Hardware.Nvidia;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Model;

namespace FanCenter.Core.Engine;

/// <summary>
/// 控制引擎：單一背景執行緒依固定週期執行
/// 「讀取感測器 → 風扇控制 → 功耗調節 → 效能模式 → 警示 → 發佈快照」。
/// <para>
/// 所有硬體存取都只在這個執行緒進行（LHM、NVML、EC 都不保證執行緒安全）。
/// UI 透過命令佇列修改設定，透過不可變的 <see cref="EngineSnapshot"/> 讀取狀態。
/// </para>
/// <para>
/// 安全機制：取得控制權前先寫入還原記錄（當機後下次啟動自動還原）；感測器失效即交還硬體；
/// 溫度達硬體極限時不論模式強制全速；控制週期連續出錯進入安全模式（全部交還硬體）。
/// </para>
/// </summary>
public sealed class ControlEngine : IDisposable
{
    private const double KeepAliveSeconds = 15;
    private const int MaxWriteFailures = 3;
    private const int MaxTickErrors = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FailSafeDuration = TimeSpan.FromSeconds(60);

    /// <summary>過熱保護用的溫度累計缺資料這麼多秒才算遺失（過了新鮮時限仍沒有讀值才開始累計）。</summary>
    private const double LostConfirmSeconds = 10;

    /// <summary>連續正常這麼多秒才解除：時有時無的感測器不會讓風扇反覆切換。</summary>
    private const double LostReleaseSeconds = 30;

    /// <summary>啟動後這麼多秒仍沒有設定裡的過熱保護溫度，就當作讀不到（LHM 約 10 秒後放棄偵測記憶體模組）。</summary>
    private const double UndetectedSeconds = 60;

    /// <summary>顯示卡的熱點或記憶體溫度遺失時，有負載就至少維持的轉速（%）。</summary>
    private const double GpuLostSensorPercent = 70;

    /// <summary>板卡功耗在預設上限的此比例以上算有負載。</summary>
    private const double GpuLoadedFraction = 0.35;

    /// <summary>兩個控制週期相隔超過此值（秒）視為睡眠喚醒（與 EC、SMU 的判斷相同）。</summary>
    private const double ResumeGapSeconds = 20;

    // 機殼風扇的熱負載下限：系統總功耗 100 W 起開始提高，500 W 時到 60%
    internal const double HeatAssistStartWatts = 100;
    internal const double HeatAssistFullWatts = 500;
    internal const double HeatAssistCeiling = 60;
    private const double HeatSmoothingSeconds = 20;

    // 雙風扇同步：溫度持續超過門檻這麼久才啟動（濾掉 CPU 短暫加速造成的尖峰）；
    // 持續低於「門檻 − 遲滯」這麼久才解除（筆電 EC 的 CPU 溫度跳動大，避免反覆開關）
    public const double FanSyncConfirmSeconds = 3;
    public const double FanSyncReleaseSeconds = 15;

    private static readonly SensorRole[] GpuRoles =
    {
        SensorRole.GpuHotSpotTemperature,
        SensorRole.GpuMemoryTemperature,
        SensorRole.GpuCoreTemperature,
    };

    private static readonly SensorRole[] CpuRoles = { SensorRole.CpuTemperature };

    /// <summary>
    /// 記憶體模組溫度警示門檻。一般 DDR5 模組約 80–85°C 開始節流（AI X1 Pro 的 SODIMM 實測約 81°C，
    /// 頻寬與 LLM 解碼速度減半）；75°C 也是副風扇強制全速的極限。
    /// </summary>
    public const double MemoryWarnTemperature = 75;

    public const double MemoryCriticalTemperature = 80;

    private readonly HardwareHub _hub;
    private readonly ModelStore _models;
    private readonly RecoveryJournal _journal;
    private readonly ILogSink _log;
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Stopwatch _clock = new();
    private readonly AlertTracker _alerts = new();
    private readonly Dictionary<string, FanRuntime> _fans = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PowerLimitRuntime> _limits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PowerModeRuntime> _modes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FanSyncRuntime> _syncs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _recoveredLimits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _recoveredModes = new(StringComparer.OrdinalIgnoreCase);

    private AppConfig _config;
    private volatile AppConfig _publishedConfig;
    private volatile EngineSnapshot? _lastSnapshot;
    private volatile HardwareLayout _layout = new(-1, Array.Empty<DeviceInfo>(), Array.Empty<ProviderInfo>());
    private Thread? _thread;
    private volatile bool _stopRequested;
    private bool _initialized;
    private bool _shutDown;
    private DateTime _origin;
    private DateTime? _lastTick;
    private double _nextTickMs;
    private int _tickErrors;
    private DateTime _failSafeUntil = DateTime.MinValue;
    private long _sequence;
    private long _lastModelSave = Environment.TickCount64;
    private int _msiOverridesSeen;
    private double? _systemHeat;

    public ControlEngine(HardwareHub hub, AppConfig config, ModelStore models, RecoveryJournal journal, ILogSink log)
    {
        _hub = hub;
        _models = models;
        _journal = journal;
        _log = log;
        _config = config.Clone();
        _publishedConfig = _config.Clone();
    }

    /// <summary>時間倍率（模擬加速用）：虛擬時鐘＝實際經過時間 × 倍率，控制週期同比例縮短。</summary>
    public double TimeScale { get; init; } = 1;

    public EngineSnapshot? LastSnapshot => _lastSnapshot;

    public HardwareLayout Layout => _layout;

    /// <summary>引擎目前採用的設定（副本，請勿修改；要修改請用 <see cref="UpdateConfig"/>）。</summary>
    public AppConfig Config => _publishedConfig;

    public bool IsRunning => _thread is { IsAlive: true };

    /// <summary>虛擬時鐘（模擬加速時比實際時間快）。</summary>
    public DateTime Now => _origin + TimeSpan.FromTicks((long)(_clock.Elapsed.Ticks * TimeScale));

    /// <summary>每個控制週期結束時觸發（在引擎執行緒上）。</summary>
    public event Action<EngineSnapshot>? SnapshotReady;

    /// <summary>硬體結構改變時觸發（在引擎執行緒上）。</summary>
    public event Action<HardwareLayout>? LayoutChanged;

    /// <summary>引擎採用新設定時觸發（在引擎執行緒上）；參數是副本，可直接存檔。</summary>
    public event Action<AppConfig>? ConfigChanged;

    private double IntervalSeconds => Math.Clamp(_config.PollIntervalMs, 200, 10_000) / 1000.0;

    private double IntervalMs => Math.Max(20, IntervalSeconds * 1000 / Math.Max(0.01, TimeScale));

    private TimeSpan FreshAge => TimeSpan.FromSeconds(Math.Max(5, 5 * IntervalSeconds));

    // ───────────────────────────── 命令（任何執行緒皆可呼叫） ─────────────────────────────

    /// <summary>在引擎執行緒上修改設定（可存取硬體結構），完成後觸發 <see cref="ConfigChanged"/>。</summary>
    public void UpdateConfig(Action<AppConfig, HardwareRegistry> mutate) => Enqueue(() =>
    {
        var before = _config.Clone();
        mutate(_config, _hub.Registry);
        MarkUserEdits(before, _config);
        OnConfigChanged();
    });

    /// <summary>整份替換設定。</summary>
    public void SubmitConfig(AppConfig config)
    {
        var copy = config.Clone();
        Enqueue(() =>
        {
            MarkUserEdits(_config, copy);
            _config = copy;
            OnConfigChanged();
        });
    }

    /// <summary>在引擎執行緒上執行任意動作（硬體物件只能在該執行緒存取）。</summary>
    public void Post(Action<HardwareHub> action) => Enqueue(() => action(_hub));

    /// <summary>清除所有學習資料，智慧控溫以預設先驗重新學習。</summary>
    public void ResetLearning() => Enqueue(() =>
    {
        _models.Reset();
        foreach (var rt in _fans.Values)
        {
            rt.Smart = new SmartFanController(rt.Channel.Id, _models);
        }

        foreach (var rt in _limits.Values)
        {
            rt.Governor = new PowerGovernor();
        }

        _log.Info("已清除學習的熱模型，將從預設值重新學習");
    });

    public void ResetMinMax() => Enqueue(() =>
    {
        foreach (var sensor in _hub.Sensors)
        {
            sensor.ResetMinMax();
        }
    });

    // ───────────────────────────── 生命週期 ─────────────────────────────

    /// <summary>以背景執行緒啟動（會在該執行緒開啟硬體）。</summary>
    public void Start()
    {
        if (_thread is not null || _initialized)
        {
            throw new InvalidOperationException("控制引擎已啟動");
        }

        _thread = new Thread(Run)
        {
            Name = "FanCenter.Control",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    /// <summary>停止並交還所有硬體控制權。</summary>
    public bool Stop(TimeSpan? timeout = null)
    {
        if (_thread is null)
        {
            Shutdown();
            return true;
        }

        _stopRequested = true;
        _wake.Set();
        if (Thread.CurrentThread == _thread)
        {
            return true;
        }

        var joined = _thread.Join(timeout ?? TimeSpan.FromSeconds(10));
        if (!joined)
        {
            _log.Error("控制引擎未能在時限內停止");
        }

        return joined;
    }

    public void Dispose()
    {
        if (Stop())
        {
            _wake.Dispose();
        }
    }

    /// <summary>同步模式（測試／命令列模擬）：開啟硬體並還原上次異常結束留下的狀態。</summary>
    public void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        _origin = DateTime.UtcNow;
        _clock.Start();
        _hub.Open();
        ApplyDisabledDevices();
        RecoverPreviousSession();
        EnsureConfigs();
        _layout = HardwareLayout.From(_hub);
        PublishConfig();
        SafeInvoke(LayoutChanged, _layout);
    }

    /// <summary>執行一個控制週期（同步模式使用；背景模式由引擎執行緒呼叫）。</summary>
    public EngineSnapshot? Step(DateTime nowUtc)
    {
        if (_thread is not null && Thread.CurrentThread != _thread)
        {
            throw new InvalidOperationException("引擎以背景執行緒運作時不可從外部呼叫 Step");
        }

        Initialize();
        DrainCommands();
        var started = Stopwatch.GetTimestamp();
        try
        {
            Tick(nowUtc);
            _tickErrors = 0;
        }
        catch (Exception ex)
        {
            _tickErrors++;
            _log.Error($"控制週期發生錯誤（連續第 {_tickErrors} 次）", ex);
            if (_tickErrors >= MaxTickErrors && nowUtc >= _failSafeUntil)
            {
                EnterFailSafe(nowUtc);
            }
        }

        try
        {
            var snapshot = BuildSnapshot(nowUtc, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            _lastSnapshot = snapshot;
            SafeInvoke(SnapshotReady, snapshot);
            return snapshot;
        }
        catch (Exception ex)
        {
            _log.Error("建立狀態快照失敗", ex);
            return _lastSnapshot;
        }
    }

    /// <summary>同步模式結束：交還控制權、還原功耗設定、儲存學習資料。</summary>
    public void Shutdown()
    {
        if (!_initialized || _shutDown)
        {
            return;
        }

        _shutDown = true;
        var now = _lastTick ?? Now;
        foreach (var rt in _fans.Values)
        {
            ReleaseFan(rt, force: false);
        }

        if (_config.RestorePowerOnExit)
        {
            foreach (var rt in _limits.Values.Where(r => r.Owned))
            {
                RestorePowerLimit(rt, now);
            }

            foreach (var rt in _modes.Values.Where(r => r.Managed))
            {
                RestorePowerMode(rt, now);
            }
        }
        else
        {
            // 使用者選擇保留功耗設定：下次啟動不要當成異常結束去還原
            _journal.Update(s =>
            {
                s.PowerLimitRestore.Clear();
                s.PowerModeRestore.Clear();
                s.SmuLimits = null;
            });
        }

        try
        {
            _models.Save();
        }
        catch (Exception ex)
        {
            _log.Warn("儲存熱模型失敗", ex);
        }

        _log.Info("控制引擎已停止，風扇已交還硬體控制");
    }

    private void Run()
    {
        try
        {
            Initialize();
            while (!_stopRequested)
            {
                DrainCommands();
                var nowMs = _clock.Elapsed.TotalMilliseconds;
                if (nowMs >= _nextTickMs)
                {
                    Step(Now);
                    _nextTickMs += IntervalMs;
                    var after = _clock.Elapsed.TotalMilliseconds;
                    if (_nextTickMs < after)
                    {
                        _nextTickMs = after; // 週期超時：不補跑，直接從現在開始
                    }

                    continue;
                }

                _wake.WaitOne(TimeSpan.FromMilliseconds(Math.Clamp(_nextTickMs - nowMs, 1, 500)));
            }
        }
        catch (Exception ex)
        {
            _log.Error("控制引擎異常終止", ex);
        }
        finally
        {
            Shutdown();
        }
    }

    // ───────────────────────────── 控制週期 ─────────────────────────────

    private void Tick(DateTime now)
    {
        var dt = _lastTick is DateTime last ? (now - last).TotalSeconds : IntervalSeconds;
        if (dt > ResumeGapSeconds)
        {
            // 睡眠喚醒：之前的溫度走勢和現在不連續，接著算會把睡眠前後的溫差當成幾秒內的暴升
            foreach (var rt in _fans.Values)
            {
                rt.Smart.Restart();
            }
        }

        dt = Math.Clamp(dt, 0.05, 5);
        _lastTick = now;
        var freshAge = FreshAge;

        _hub.Update(now);
        if (_hub.Registry.Version != _layout.Version)
        {
            if (EnsureConfigs())
            {
                PublishConfig();
            }

            _layout = HardwareLayout.From(_hub);
            SafeInvoke(LayoutChanged, _layout);
        }

        UpdateSystemHeat(dt, now, freshAge);
        UpdateFanSync(dt, now, freshAge);

        foreach (var fan in _hub.Fans)
        {
            var rt = FanRuntimeFor(fan);
            try
            {
                ControlFan(fan, rt, dt, now, freshAge);
            }
            catch (Exception ex)
            {
                // 單一風扇出錯不影響其他風扇：交還硬體並稍後重試
                ReportFanError(rt, $"控制發生錯誤：{ex.Message}", ex);
                ReleaseFan(rt, force: true);
                rt.LastMode = null;
                rt.RetryAfter = now + RetryDelay;
                rt.Status = "控制發生錯誤 → 已交還硬體";
            }
        }

        foreach (var channel in _hub.PowerLimits)
        {
            var rt = LimitRuntimeFor(channel);
            try
            {
                ControlPowerLimit(channel, rt, dt, now, freshAge);
            }
            catch (Exception ex)
            {
                rt.Error = ex.Message;
                rt.RetryAfter = now + RetryDelay;
                _log.Warn($"功耗控制發生錯誤：{channel.Name}", ex);
            }
        }

        foreach (var channel in _hub.PowerModes)
        {
            var rt = ModeRuntimeFor(channel);
            try
            {
                ControlPowerMode(channel, rt, now);
            }
            catch (Exception ex)
            {
                rt.Error = ex.Message;
                rt.RetryAfter = now + RetryDelay;
                _log.Warn($"效能模式控制發生錯誤：{channel.Name}", ex);
            }
        }

        EvaluateAlerts(dt, now, freshAge);
        MarkControlSensors();
        MaybeSaveModels();
    }

    /// <summary>
    /// 標記下個週期必須維持新鮮資料的感測器：非自動模式風扇的轉速／工作週期、溫度條件、曲線、功耗與負載來源，
    /// 以及受管理功耗上限所在裝置的 GPU 溫度與功耗。其餘感測器只供顯示，provider 可在螢幕關閉時降低輪詢頻率。
    /// </summary>
    private void MarkControlSensors()
    {
        var used = new HashSet<Sensor>();
        void Add(string? sensorId)
        {
            if (_hub.FindSensor(sensorId) is { } sensor)
            {
                used.Add(sensor);
            }
        }

        foreach (var fan in _hub.Fans)
        {
            if (!fan.CanControl)
            {
                continue;
            }

            var fc = _config.Fans.GetValueOrDefault(fan.Id);
            if (fc is null || fc.Mode == FanControlMode.Auto)
            {
                // 自動模式下仍由引擎守極限溫度的風扇（見 FailsafePercent）：螢幕關閉時也要維持新鮮資料
                if (fan.FailsafePercent is not null)
                {
                    used.UnionWith(GuardSensors(fan, fc ?? new FanConfig()));
                }

                continue;
            }

            if (fan.RpmSensor is { } rpm)
            {
                used.Add(rpm);
            }

            if (fan.DutySensor is { } duty)
            {
                used.Add(duty);
            }

            Add(fc.Curve.SensorId);
            foreach (var c in fc.Smart.Constraints.Where(c => c.Enabled))
            {
                Add(c.SensorId);
                Add(c.PowerSensorId);
                Add(c.LoadSensorId);
            }
        }

        foreach (var channel in _hub.PowerLimits)
        {
            if (_config.PowerLimits.GetValueOrDefault(channel.Id) is { Mode: not PowerLimitMode.Unmanaged })
            {
                var roles = GovernedRoles(channel.Device);
                var powerRole = PowerRole(channel.Device);
                used.UnionWith(channel.Device.Sensors.Where(s => roles.Contains(s.Role) || s.Role == powerRole));
            }
        }

        foreach (var sensor in _hub.Registry.Devices.SelectMany(d => d.Sensors))
        {
            sensor.UsedByControl = used.Contains(sensor);
        }
    }

    // ───────────────────────────── 風扇 ─────────────────────────────

    private void ControlFan(IFanChannel fan, FanRuntime rt, double dt, DateTime now, TimeSpan freshAge)
    {
        var fc = _config.Fans.GetValueOrDefault(fan.Id);
        var mode = fc?.Mode ?? FanControlMode.Auto;
        rt.Emergency = false;
        rt.Demand = null;
        rt.OwnDemand = null;
        rt.Following = false;
        rt.CurveInput = null;
        if (mode != FanControlMode.Smart)
        {
            rt.LastSmart = null;
        }

        if (mode != FanControlMode.Smart || !fan.CanControl || !fan.Device.PollingEnabled || !HasConditions(fc))
        {
            rt.LostProtection = null;
            rt.MissingSeconds = 0;
            rt.PresentSeconds = 0;
            rt.LastNeeds.Clear();
        }

        if (!fan.CanControl)
        {
            // 執行中失去控制權（例如另一套溫控程式啟動、EC 配置被改）：放掉擁有權，provider 自己決定要不要寫回
            ReleaseFan(rt, force: false);
            rt.LastMode = mode;
            rt.Status = fan.ReadOnlyReason is { } why ? $"僅監控：{why}" : "僅監控（此風扇不支援軟體控制）";
            return;
        }

        if (fc is null || mode == FanControlMode.Auto || !fan.Device.PollingEnabled || now < _failSafeUntil)
        {
            // 硬體自動控制顧不到的溫度（例如 EC 副風扇的 BIOS 表不看記憶體溫度）：到達極限時仍暫時接手全速
            if (mode == FanControlMode.Auto && fan.FailsafePercent is not null && fan.Device.PollingEnabled && now >= _failSafeUntil
                && CheckHardLimit(rt, GuardSensors(fan, fc ?? new FanConfig()), now, freshAge) is string guard)
            {
                var full = Math.Max(fan.AllowsZero ? 0 : fan.MinPercent, fan.MaxPercent);
                rt.LastMode = null; // 解除後交還硬體；之後切到其他模式時重新同步
                rt.Emergency = true;
                rt.Demand = full;
                rt.Status = $"⚠ 溫度極限保護（自動模式）：{guard} → 全速";
                rt.Shaper.Sync(full);
                WriteFan(rt, ToHardware(fan, full), now);
                return;
            }

            ReleaseFan(rt, force: false);
            rt.LastMode = mode;
            rt.Status = now < _failSafeUntil ? "安全模式：已交還硬體控制"
                : !fan.Device.PollingEnabled ? "裝置已停用監控 → 硬體自動"
                : "自動（由硬體／驅動程式控制）";
            return;
        }

        if (now < rt.RetryAfter)
        {
            rt.Status = $"控制失敗，已交還硬體（{(rt.RetryAfter - now).TotalSeconds:0} 秒後重試）";
            return;
        }

        if (rt.LastMode != mode)
        {
            // 模式切換：從實際轉速開始，避免跳動
            var start = fan.LastCommandedPercent ?? Fresh(fan.DutySensor, now, freshAge) ?? (mode == FanControlMode.Manual ? fc.ManualPercent : 50);
            rt.Shaper.Sync(start);
            rt.Smart.Restart();
            rt.Curve.Reset();
            rt.LastMode = mode;
        }

        var hwMin = fan.AllowsZero ? 0 : fan.MinPercent;
        var hwMax = Math.Max(hwMin, fan.MaxPercent);
        var lo = Math.Clamp(Math.Max(fc.MinPercent, hwMin), hwMin, hwMax);
        var hi = Math.Clamp(fc.MaxPercent, lo, hwMax);

        // 機殼風扇：系統熱負載越大，最低轉速越高（先把機殼內的熱空氣排掉）
        if (mode == FanControlMode.Smart && fc.Smart.HeatLoadAssist)
        {
            lo = HeatLoadFloor(lo, hi);
        }

        // 智慧功耗調節正在壓低這顆風扇負責的裝置的功耗時，風扇維持在上限：先把效能恢復，再談降噪音
        if (mode == FanControlMode.Smart && IsPowerThrottled(fan, now, freshAge))
        {
            lo = hi;
        }

        // 雙風扇同步：跟上同組風扇自己算出的需求（不超過這個風扇的最高轉速）
        double? follow = rt.SyncFloor is double floor ? Math.Min(floor, hi) : null;

        double? target = null;
        double? own = null;
        double rampUp, rampDown, delay;
        var emergency = false;
        string status;

        switch (mode)
        {
            case FanControlMode.Manual:
                target = Math.Clamp(fc.ManualPercent, hwMin, hwMax);
                own = target;
                (rampUp, rampDown, delay) = (100.0, 100.0, 0.0);
                status = $"手動 {target:0}%";
                break;

            case FanControlMode.Curve:
            {
                (rampUp, rampDown, delay) = (10.0, 3.0, 5.0);
                if (!string.Equals(rt.CurveSensorId, fc.Curve.SensorId, StringComparison.OrdinalIgnoreCase))
                {
                    rt.Curve.Reset();
                    rt.CurveSensorId = fc.Curve.SensorId;
                }

                var sensor = _hub.FindSensor(fc.Curve.SensorId);
                if (Fresh(sensor, now, freshAge) is double temperature)
                {
                    rt.CurveInput = temperature;
                    target = Math.Clamp(rt.Curve.Evaluate(fc.Curve.Points, temperature, fc.Curve.Hysteresis), lo, hi);
                    own = target;
                    status = $"曲線：{ConfigFactory.LabelFor(sensor!)} {temperature:0.0}°C → {target:0}%";
                }
                else if (sensor is not null && fan.FailsafePercent is double safe)
                {
                    target = Math.Clamp(safe, hwMin, hwMax);
                    own = target;
                    status = $"曲線：溫度感測器沒有資料 → 安全轉速 {target:0}%";
                }
                else
                {
                    status = sensor is null ? "曲線：尚未選擇溫度感測器 → 交還硬體" : "曲線：溫度感測器沒有資料 → 交還硬體";
                }

                break;
            }

            default:
            {
                var (up, down, spinDown) = SmartTuningTable.Acoustics(fc.Smart.Profile);
                rampUp = fc.Smart.RampUpPerSecond ?? up;
                rampDown = fc.Smart.RampDownPerSecond ?? down;
                delay = fc.Smart.SpinDownDelaySeconds ?? spinDown;
                if (!HasConditions(fc))
                {
                    rt.LastSmart = null;
                    status = "智慧控溫：尚未設定溫度條件 → 交還硬體";
                    break;
                }

                var output = rt.Smart.Compute(BuildSmartInput(fan, fc, rt, dt, now, freshAge, lo, hi, follow ?? 0));
                rt.LastSmart = output;
                var missing = MissingProtection(fan, fc, now, freshAge);
                TrackLostProtection(fan, fc, rt, missing, dt, now, freshAge);
                RememberNeeds(rt, output);
                if (output.AllStale && fan.FailsafePercent is double safe)
                {
                    // 硬體自己的自動控制不可靠的風扇：讀不到溫度時用安全轉速，不交還硬體
                    target = Math.Max(Math.Clamp(safe, hwMin, hwMax), NeedOf(missing, rt, hi, hwMax));
                    own = target;
                    status = $"智慧控溫：溫度感測器沒有資料 → 安全轉速 {target:0}%";
                }
                else if (output.AllStale)
                {
                    status = "智慧控溫：溫度感測器沒有資料 → 交還硬體";
                }
                else
                {
                    target = output.Demand;
                    own = output.OwnDemand;
                    emergency = output.Emergency;
                    status = output.Summary;
                    if (rt.LostProtection is not null || missing.Count > 0)
                    {
                        // 其他溫度照常控制（含臨界保護）；讀不到的條件維持它最後一次需要的轉速，確定遺失後再加上安全轉速。
                        // 顯示卡沒有負載時不需要
                        var atLeast = lo;
                        if (fan.Device.Kind != DeviceKind.Gpu || GpuUnderLoad(fan.Device, now, freshAge))
                        {
                            atLeast = Math.Max(lo, NeedOf(missing, rt, hi, hwMax));
                            if (rt.LostProtection is not null)
                            {
                                atLeast = Math.Max(atLeast, fan.FailsafePercent is double safeDuty ? Math.Clamp(safeDuty, hwMin, hwMax) : Math.Min(GpuLostSensorPercent, hi));
                            }
                        }

                        target = Math.Max(output.Demand, atLeast);
                        own = Math.Max(output.OwnDemand, atLeast);
                        if (rt.LostProtection is not null)
                        {
                            status = $"讀不到 {rt.LostProtection} 的溫度 → 至少 {atLeast:0}% ｜ {status}";
                        }
                    }
                }

                break;
            }
        }

        // 最後防線：不論哪種軟體模式，裝置溫度到達硬體極限就全速
        if (CheckHardLimit(rt, GuardSensors(fan, fc), now, freshAge) is string reason)
        {
            target = hwMax;
            own = hwMax;
            emergency = true;
            status = $"⚠ 溫度極限保護：{reason} → 全速";
        }

        if (target is not double desired)
        {
            ReleaseFan(rt, force: false);
            rt.LastMode = null; // 恢復時重新同步
            rt.Status = status;
            return;
        }

        // 手動、曲線模式在這裡跟上同組風扇（智慧控溫已在控制器內處理，才能同時凍結積分）
        if (follow is double f && f > desired)
        {
            desired = f;
        }

        rt.OwnDemand = own;
        rt.Following = own is double o && desired > o + 0.5;
        if (rt.Following)
        {
            status += $" ｜ {rt.SyncLabel ?? "雙風扇同步"}：跟隨 {rt.SyncLeader} → {desired:0}%";
        }
        else if (rt.SyncActive)
        {
            status += " ｜ 雙風扇同步中";
        }

        rt.Emergency = emergency;
        rt.Demand = desired;
        rt.Status = status;
        var shaped = rt.Shaper.Step(desired, dt, rampUp, rampDown, delay, emergency);
        WriteFan(rt, ToHardware(fan, shaped), now);
    }

    private SmartInput BuildSmartInput(IFanChannel fan, FanConfig fc, FanRuntime rt, double dt, DateTime now, TimeSpan freshAge, double lo, double hi, double follow)
    {
        var constraints = new List<ConstraintInput>(fc.Smart.Constraints.Count);
        foreach (var c in fc.Smart.Constraints)
        {
            if (!c.Enabled || string.IsNullOrEmpty(c.SensorId))
            {
                continue;
            }

            var sensor = _hub.FindSensor(c.SensorId);
            double? power = null, load = null;
            if (c.UseModel)
            {
                power = Fresh(_hub.FindSensor(c.PowerSensorId), now, freshAge);
                load = Fresh(_hub.FindSensor(c.LoadSensorId), now, freshAge) / 100.0;
            }

            constraints.Add(new ConstraintInput
            {
                Config = c,
                Name = c.Label ?? (sensor is null ? c.SensorId : ConfigFactory.LabelFor(sensor)),
                Temperature = Fresh(sensor, now, freshAge),
                PowerW = power,
                MemLoad01 = load,
            });
        }

        // 模型學習要用「風扇實際收到的值」（含硬體最低轉速的截斷；指令只是下限的通道再取硬體實際用的值）
        var applied = rt.Shaper.Current is double current ? ToHardware(fan, current) : fan.LastCommandedPercent ?? lo;
        applied = fan.EffectivePercent(applied) ?? applied;
        return new SmartInput
        {
            Dt = dt,
            AppliedDuty = applied,
            MinDuty = lo,
            MaxDuty = hi,
            Ambient = _config.AmbientTemperature,
            Learning = _config.LearningEnabled,
            RateLimitedUp = rt.Shaper.LastRateLimitedUp,
            FollowDuty = follow,
            Constraints = constraints,
        };
    }

    /// <summary>
    /// 記下每個過熱保護溫度需要的轉速（只在有讀值時更新），讀不到的期間用它代替，見 <see cref="NeedOf"/>。
    /// 記的是這個條件自己的需求，不是風扇當時的轉速：別的溫度剛好讓風扇全速時，不該因此一直吵下去。
    /// </summary>
    private static void RememberNeeds(FanRuntime rt, SmartOutput output)
    {
        foreach (var c in output.Constraints)
        {
            var limit = SmartTuningTable.HardLimit(c.Role);
            if (c is { Stale: false, Temperature: double temperature } && double.IsFinite(limit))
            {
                var atLimit = temperature >= Math.Min(c.Critical, limit - 3);
                rt.LastNeeds[c.SensorId] = (atLimit ? 100 : Math.Min(c.Demand, 100), atLimit);
            }
        }
    }

    /// <summary>
    /// 讀不到的溫度最後一次需要的轉速（%），取最高的一個；沒有就是 0。
    /// 已經到臨界或硬體極限的以全速計，不受使用者的最高轉速限制（和硬體極限保護相同）。
    /// </summary>
    private static double NeedOf(IReadOnlyList<(string SensorId, string Label)> missing, FanRuntime rt, double hi, double hwMax) =>
        missing
            .Select(m => rt.LastNeeds.TryGetValue(m.SensorId, out var need) ? (need.AtLimit ? hwMax : Math.Min(need.Percent, hi)) : 0)
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>
    /// 追蹤智慧控溫條件中遺失的過熱保護溫度。其他條件照常運作時，遺失的那個會默默失去作用：
    /// 記憶體溫度讀不到、SSD 還讀得到時，副風扇只看 SSD 就停在最低轉速；顯示卡的熱點與記憶體溫度來自同一次讀取，
    /// 失敗時只剩核心溫度，要等核心接近目標才加速，熱點（高 10–25°C）早已超過極限。
    /// </summary>
    private void TrackLostProtection(IFanChannel fan, FanConfig fc, FanRuntime rt, IReadOnlyList<(string SensorId, string Label)> missing, double dt, DateTime now, TimeSpan freshAge)
    {
        var undetected = missing.Count > 0 ? null : UndetectedProtection(fan, fc, now, freshAge);
        if ((missing.Count > 0 ? missing[0].Label : undetected) is not { } label)
        {
            rt.PresentSeconds += dt;
            if (rt.PresentSeconds >= LostReleaseSeconds)
            {
                rt.MissingSeconds = 0;
                if (rt.LostProtection is not null)
                {
                    _log.Info($"風扇 {fan.Name}：{rt.LostProtection} 的溫度已恢復");
                    rt.LostProtection = null;
                }
            }

            return;
        }

        rt.PresentSeconds = 0;
        rt.MissingSeconds += dt;
        if (rt.LostProtection is null && rt.MissingSeconds >= (undetected is null ? LostConfirmSeconds : UndetectedSeconds))
        {
            rt.LostProtection = label;
            _log.Warn($"風扇 {fan.Name}：讀不到 {label} 的溫度，其他溫度無法代替它，先提高最低轉速");
        }
    }

    /// <summary>智慧控溫的條件中，原本讀得到、現在沒有資料的過熱保護溫度。</summary>
    private List<(string SensorId, string Label)> MissingProtection(IFanChannel fan, FanConfig fc, DateTime now, TimeSpan freshAge)
    {
        var missing = new List<(string SensorId, string Label)>();
        var gpuFan = fan.Device.Kind == DeviceKind.Gpu;
        if (fan.FailsafePercent is null && !gpuFan)
        {
            return missing;
        }

        foreach (var c in fc.Smart.Constraints.Where(c => c.Enabled))
        {
            if (_hub.FindSensor(c.SensorId) is not { LastValid: not null } sensor || !sensor.Device.PollingEnabled
                || !double.IsFinite(SmartTuningTable.HardLimit(sensor.Role)) || Fresh(sensor, now, freshAge) is not null
                || (gpuFan && sensor.Device != fan.Device))
            {
                continue;
            }

            // 顯示卡整張都沒有資料是休眠，不是故障；熱點一定比核心熱，熱點還在就不缺核心
            if (sensor.Device.Kind == DeviceKind.Gpu
                && (!HasTemperature(sensor.Device, null, now, freshAge)
                    || (sensor.Role == SensorRole.GpuCoreTemperature && HasTemperature(sensor.Device, SensorRole.GpuHotSpotTemperature, now, freshAge))))
            {
                continue;
            }

            missing.Add((sensor.Id, ConfigFactory.LabelFor(sensor)));
        }

        return missing;
    }

    /// <summary>
    /// 設定裡有、這次執行卻從來沒讀到過的過熱保護溫度。拔掉的模組不算，但下面兩種是啟動時沒偵測到（LHM 只偵測一次）：
    /// 同一張顯示卡有核心溫度，熱點或記憶體接面卻沒出現；或一個記憶體模組都沒有（至少會有一條）。
    /// </summary>
    private string? UndetectedProtection(IFanChannel fan, FanConfig fc, DateTime now, TimeSpan freshAge)
    {
        if (fan.Device.Kind == DeviceKind.Gpu)
        {
            var absent = fc.Smart.Constraints.FirstOrDefault(c => c.Enabled
                && c.Role is SensorRole.GpuHotSpotTemperature or SensorRole.GpuMemoryTemperature
                && c.SensorId.StartsWith(fan.Device.Id + "/", StringComparison.OrdinalIgnoreCase)
                && _hub.FindSensor(c.SensorId)?.LastValid is null);
            return absent is not null && HasTemperature(fan.Device, null, now, freshAge) ? absent.Label ?? absent.SensorId : null;
        }

        return fan.FailsafePercent is not null
               && fc.Smart.Constraints.Any(c => c.Enabled && c.Role == SensorRole.MemoryModuleTemperature)
               && !_hub.Sensors.Any(s => s.Role == SensorRole.MemoryModuleTemperature)
            ? "記憶體模組"
            : null;
    }

    private static bool HasTemperature(Device device, SensorRole? role, DateTime now, TimeSpan freshAge) =>
        device.Sensors.Any(s => s.Kind == SensorKind.Temperature && (role is null || s.Role == role) && Fresh(s, now, freshAge) is not null);

    private static bool HasConditions(FanConfig? fc) =>
        fc is not null && fc.Smart.Constraints.Any(c => c.Enabled && !string.IsNullOrEmpty(c.SensorId));

    /// <summary>顯示卡是否有負載（讀不到功耗時當作有）。</summary>
    private bool GpuUnderLoad(Device gpu, DateTime now, TimeSpan freshAge)
    {
        var rated = _hub.PowerLimits.FirstOrDefault(p => p.Device == gpu)?.DefaultWatts ?? 250;
        return Fresh(gpu.FindByRole(SensorRole.GpuPower), now, freshAge) is not double watts || watts >= GpuLoadedFraction * rated;
    }

    /// <summary>
    /// 此風扇要守護的溫度：有硬體極限、而且是這顆風扇負責的感測器（有宣告冷卻角色的風扇看角色，
    /// 例如 EC 副風扇顧所有記憶體模組；其餘看所在裝置）＋設定中引用的感測器。
    /// </summary>
    private IEnumerable<Sensor> GuardSensors(IFanChannel fan, FanConfig fc)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owned = fan.CoolingRoles is { Count: > 0 } roles
            ? _hub.Sensors.Where(s => roles.Contains(s.Role) && s.Device.PollingEnabled)
            : fan.Device.Sensors;
        foreach (var sensor in owned)
        {
            if (double.IsFinite(SmartTuningTable.HardLimit(sensor.Role)) && seen.Add(sensor.Id))
            {
                yield return sensor;
            }
        }

        foreach (var c in fc.Smart.Constraints)
        {
            if (c.Enabled && _hub.FindSensor(c.SensorId) is { } sensor && double.IsFinite(SmartTuningTable.HardLimit(sensor.Role)) && seen.Add(sensor.Id))
            {
                yield return sensor;
            }
        }

        if (_hub.FindSensor(fc.Curve.SensorId) is { } curve && double.IsFinite(SmartTuningTable.HardLimit(curve.Role)) && seen.Add(curve.Id))
        {
            yield return curve;
        }
    }

    /// <summary>硬體極限判斷：連續兩個週期超過（或超過 2°C 以上）才觸發，降到極限 −3°C 以下才解除。</summary>
    private static string? CheckHardLimit(FanRuntime rt, IEnumerable<Sensor> sensors, DateTime now, TimeSpan freshAge)
    {
        string? over = null;
        var severe = false;
        var near = false;
        foreach (var sensor in sensors)
        {
            if (Fresh(sensor, now, freshAge) is not double t)
            {
                continue;
            }

            var limit = SmartTuningTable.HardLimit(sensor.Role);
            if (t >= limit)
            {
                over ??= $"{ConfigFactory.LabelFor(sensor)} {t:0}°C ≥ {limit:0}°C";
                severe |= t >= limit + 2;
            }

            near |= t >= limit - 3;
        }

        rt.HardLimitTicks = over is null ? 0 : rt.HardLimitTicks + 1;
        if (over is not null && (severe || rt.HardLimitTicks >= 2))
        {
            rt.HardLimitLatched = true;
            rt.HardLimitReason = over;
        }
        else if (!near)
        {
            rt.HardLimitLatched = false;
        }

        return rt.HardLimitLatched ? rt.HardLimitReason ?? "溫度接近極限" : null;
    }

    private static double ToHardware(IFanChannel fan, double percent)
    {
        if (fan.AllowsZero && percent <= 0.5)
        {
            return 0;
        }

        var min = fan.AllowsZero ? Math.Max(0, fan.MinPercent) : fan.MinPercent;
        return Math.Round(Math.Clamp(percent, min, Math.Max(min, fan.MaxPercent)), 1);
    }

    private void WriteFan(FanRuntime rt, double percent, DateTime now)
    {
        var fan = rt.Channel;
        var due = !rt.Owned
                  || rt.LastWritten is not double last
                  || Math.Abs(percent - last) >= 0.5
                  || (now - rt.LastWriteUtc).TotalSeconds >= KeepAliveSeconds;
        if (!due)
        {
            return;
        }

        try
        {
            if (!rt.Owned)
            {
                // 先記錄再動手：就算寫入途中當機，下次啟動也知道要還原
                _journal.Update(s =>
                {
                    if (!s.OwnedFans.Contains(fan.Id))
                    {
                        s.OwnedFans.Add(fan.Id);
                    }
                });
            }

            fan.SetPercent(percent);
            if (!rt.Owned)
            {
                _log.Info($"取得風扇控制：{ConfigFactory.ShortDeviceName(fan.Device)} / {fan.Name}");
            }

            rt.Owned = true;
            rt.LastWritten = percent;
            rt.LastWriteUtc = now;
            rt.Failures = 0;
            rt.Error = null;
            rt.LastLoggedError = null;
        }
        catch (Exception ex)
        {
            rt.Failures++;
            ReportFanError(rt, ex.Message, ex);
            if (rt.Failures >= MaxWriteFailures)
            {
                ReleaseFan(rt, force: true);
                rt.Failures = 0;
                rt.LastMode = null;
                rt.RetryAfter = now + RetryDelay;
            }
        }
    }

    private void ReleaseFan(FanRuntime rt, bool force)
    {
        if (!rt.Owned && !force)
        {
            return;
        }

        var fan = rt.Channel;
        var wasOwned = rt.Owned;
        try
        {
            fan.Release();
            rt.Owned = false;
            rt.LastWritten = null;
            if (wasOwned)
            {
                _log.Info($"已將 {ConfigFactory.ShortDeviceName(fan.Device)} / {fan.Name} 交還硬體控制");
            }

            _journal.Update(s => s.OwnedFans.Remove(fan.Id));
        }
        catch (Exception ex)
        {
            // 保持 Owned，下個週期再試
            ReportFanError(rt, $"交還硬體控制失敗：{ex.Message}", ex);
        }
    }

    private void ReportFanError(FanRuntime rt, string message, Exception ex)
    {
        rt.Error = message;
        if (rt.LastLoggedError != message)
        {
            rt.LastLoggedError = message;
            _log.Warn($"風扇 {rt.Channel.Name}：{message}", ex);
        }
    }

    private FanRuntime FanRuntimeFor(IFanChannel fan)
    {
        if (!_fans.TryGetValue(fan.Id, out var rt))
        {
            rt = new FanRuntime(fan, new SmartFanController(fan.Id, _models));
            _fans[fan.Id] = rt;
        }

        rt.Channel = fan;
        return rt;
    }

    // ───────────────────────────── 雙風扇同步 ─────────────────────────────

    /// <summary>
    /// 共用散熱模組的雙風扇同步：筆電的 CPU／GPU 風扇吹同一組熱導管與鰭片。CPU 或 GPU 任一溫度持續超過門檻時，
    /// 同組每個風扇的最低轉速拉到其他風扇（上一週期）自己算出的需求，兩個風扇就以較高的那個轉速一起運轉。
    /// 參考的是「自己的」需求而不是同步後的轉速，兩個風扇才不會互相鎖在高轉速；
    /// 多出來的風量讓溫度下降後，主導的風扇需求降低，另一個也跟著降。CPU 與 GPU 都持續低於「門檻 − 遲滯」才解除。
    /// </summary>
    private void UpdateFanSync(double dt, DateTime now, TimeSpan freshAge)
    {
        foreach (var rt in _fans.Values)
        {
            rt.SyncActive = false;
            rt.SyncFloor = null;
            rt.SyncLeader = null;
            rt.SyncLabel = null;
        }

        UpdateSameCardSync(now);

        var cfg = _config.FanSync ?? new FanSyncConfig();
        var groups = _hub.Fans
            .Where(f => f.CanControl && f.Device.Kind == DeviceKind.Laptop)
            .GroupBy(f => f.Device.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .ToList();
        foreach (var gone in _syncs.Keys.Where(k => !groups.Any(g => string.Equals(g.Key, k, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            _syncs.Remove(gone);
        }

        foreach (var group in groups)
        {
            if (!_syncs.TryGetValue(group.Key, out var sync))
            {
                sync = new FanSyncRuntime();
                _syncs[group.Key] = sync;
            }

            var fans = group.ToList();
            var sensors = SyncSensors(fans).ToList();
            var (cpu, cpuSensor) = Hottest(sensors.Where(s => s.Role == SensorRole.CpuTemperature), now, freshAge);
            var (gpu, gpuSensor) = Hottest(sensors.Where(s => GpuRoles.Contains(s.Role)), now, freshAge);
            var controlled = fans.Where(f => UnderSoftwareControl(f, now)).ToList();
            var ready = cfg.Enabled && controlled.Count >= 2;

            // 一律以「持續超過門檻」判斷：EC 的 CPU 溫度偶爾會瞬間跳到臨界值附近，那一下過熱的風扇自己會全速，
            // 不必把另一個風扇也拉起來；真的持續過熱時溫度一定超過門檻，3 秒內就會同步
            var over = cpu >= cfg.CpuThreshold || gpu >= cfg.GpuThreshold;
            var clear = !(cpu >= cfg.CpuThreshold - cfg.Hysteresis) && !(gpu >= cfg.GpuThreshold - cfg.Hysteresis);
            var names = string.Join("、", fans.Select(f => f.Name));

            if (!ready)
            {
                if (sync.Active)
                {
                    _log.Info($"雙風扇同步解除：{(cfg.Enabled ? "有風扇已改回自動模式" : "已關閉同步")}");
                }

                sync.Active = false;
                sync.OverSeconds = 0;
                sync.ClearSeconds = 0;
            }
            else if (!sync.Active)
            {
                sync.OverSeconds = over ? sync.OverSeconds + dt : 0;
                if (sync.OverSeconds >= FanSyncConfirmSeconds)
                {
                    sync.Active = true;
                    sync.ClearSeconds = 0;
                    sync.Reason = cpu >= cfg.CpuThreshold
                        ? $"{ConfigFactory.LabelFor(cpuSensor!)} {cpu:0}°C ≥ {cfg.CpuThreshold:0}°C"
                        : $"{ConfigFactory.LabelFor(gpuSensor!)} {gpu:0}°C ≥ {cfg.GpuThreshold:0}°C";
                    _log.Info($"雙風扇同步啟動：{sync.Reason}，{names}以相同轉速運轉");
                }
            }
            else
            {
                sync.ClearSeconds = clear ? sync.ClearSeconds + dt : 0;
                if (sync.ClearSeconds >= FanSyncReleaseSeconds)
                {
                    sync.Active = false;
                    sync.OverSeconds = 0;
                    _log.Info($"雙風扇同步解除：CPU {Celsius(cpu)}、GPU {Celsius(gpu)}，已持續 {FanSyncReleaseSeconds:0} 秒低於門檻 −{cfg.Hysteresis:0}°C");
                }
            }

            if (sync.Active)
            {
                foreach (var fan in controlled)
                {
                    var rt = FanRuntimeFor(fan);
                    rt.SyncActive = true;
                    foreach (var other in controlled.Where(o => !ReferenceEquals(o, fan)))
                    {
                        var leader = FanRuntimeFor(other);
                        if (leader.OwnDemand is double demand && demand > (rt.SyncFloor ?? double.NegativeInfinity))
                        {
                            rt.SyncFloor = demand;
                            rt.SyncLeader = other.Name;
                        }
                    }
                }
            }

            var status = !cfg.Enabled ? "已關閉"
                : controlled.Count < 2 ? $"待命：{names}都設為手動、曲線或智慧控溫時才會同步"
                : sync.Active ? $"同步中：{sync.Reason}"
                : $"待命：CPU {Celsius(cpu)}／門檻 {cfg.CpuThreshold:0}°C · GPU {Celsius(gpu)}／門檻 {cfg.GpuThreshold:0}°C";
            sync.State = new FanSyncState(
                group.Key,
                fans.Select(f => f.Id).ToList(),
                cfg.Enabled,
                ready,
                sync.Active,
                cpu,
                cpuSensor is null ? null : ConfigFactory.LabelFor(cpuSensor),
                gpu,
                gpuSensor is null ? null : ConfigFactory.LabelFor(gpuSensor),
                status);
        }
    }

    /// <summary>
    /// 同一張顯示卡的風扇一律同步：它們吹的是同一片散熱器，各自的模型與積分卻會學出不同的需求
    /// （實測：一個 90% 以上、另一個停在 40–60%，熱點因此壓不下來）。兩個以上的風扇都在智慧控溫時，
    /// 每個風扇的最低轉速拉到同卡其他風扇（上一週期）自己算出的需求，一起以較高的那個轉速運轉。
    /// 參考「自己的」需求而不是同步後的轉速，才不會互相鎖在高轉速。手動、曲線或自動的風扇不參與，
    /// 使用者指定的轉速不會被改掉。
    /// </summary>
    private void UpdateSameCardSync(DateTime now)
    {
        var groups = _hub.Fans
            .Where(f => f.CanControl && f.Device.Kind == DeviceKind.Gpu)
            .GroupBy(f => f.Device.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var smart = group
                .Where(f => UnderSoftwareControl(f, now) && _config.Fans.GetValueOrDefault(f.Id) is { Mode: FanControlMode.Smart })
                .ToList();
            if (smart.Count < 2)
            {
                continue;
            }

            foreach (var fan in smart)
            {
                var rt = FanRuntimeFor(fan);
                foreach (var other in smart.Where(o => !ReferenceEquals(o, fan)))
                {
                    if (FanRuntimeFor(other).OwnDemand is double demand && demand > (rt.SyncFloor ?? double.NegativeInfinity))
                    {
                        rt.SyncFloor = demand;
                        rt.SyncLeader = other.Name;
                        rt.SyncLabel = "同卡風扇同步";
                    }
                }
            }
        }
    }

    /// <summary>同組風扇監看的 CPU／GPU 溫度：啟用中的智慧控溫條件，以及曲線模式的溫度來源。</summary>
    private IEnumerable<Sensor> SyncSensors(IEnumerable<IFanChannel> fans)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fan in fans)
        {
            if (_config.Fans.GetValueOrDefault(fan.Id) is not { } fc)
            {
                continue;
            }

            var ids = fc.Smart.Constraints.Where(c => c.Enabled).Select(c => (string?)c.SensorId);
            if (fc.Mode == FanControlMode.Curve)
            {
                ids = ids.Append(fc.Curve.SensorId);
            }

            foreach (var id in ids)
            {
                if (_hub.FindSensor(id) is { } sensor
                    && (sensor.Role == SensorRole.CpuTemperature || GpuRoles.Contains(sensor.Role))
                    && seen.Add(sensor.Id))
                {
                    yield return sensor;
                }
            }
        }
    }

    private bool UnderSoftwareControl(IFanChannel fan, DateTime now) =>
        fan.CanControl
        && fan.Device.PollingEnabled
        && now >= _failSafeUntil
        && now >= FanRuntimeFor(fan).RetryAfter
        && _config.Fans.GetValueOrDefault(fan.Id) is { Mode: not FanControlMode.Auto };

    private static (double? Value, Sensor? Sensor) Hottest(IEnumerable<Sensor> sensors, DateTime now, TimeSpan freshAge)
    {
        (double? Value, Sensor? Sensor) best = (null, null);
        foreach (var sensor in sensors)
        {
            if (Fresh(sensor, now, freshAge) is double t && (best.Value is null || t > best.Value))
            {
                best = (t, sensor);
            }
        }

        return best;
    }

    private static string Celsius(double? value) => value is double v ? $"{v:0}°C" : "--";

    // ───────────────────────────── 功耗上限 ─────────────────────────────

    private void ControlPowerLimit(IPowerLimitChannel channel, PowerLimitRuntime rt, double dt, DateTime now, TimeSpan freshAge)
    {
        var pc = _config.PowerLimits.GetValueOrDefault(channel.Id);
        var mode = pc?.Mode ?? PowerLimitMode.Unmanaged;
        rt.Throttling = false;
        rt.GoverningName = null;
        if (rt.LastMode != mode)
        {
            rt.Governor = new PowerGovernor();
            rt.LastMode = mode;
        }

        if (!channel.CanControl)
        {
            rt.Status = channel.ReadOnlyReason ?? "此裝置不支援調整功耗上限";
            return;
        }

        if (pc is null || mode == PowerLimitMode.Unmanaged || !channel.Device.PollingEnabled)
        {
            if (rt.Owned && now >= rt.RetryAfter)
            {
                RestorePowerLimit(rt, now);
            }

            rt.Status = "未管理（維持目前設定）";
            return;
        }

        if (now < rt.RetryAfter)
        {
            rt.Status = $"設定失敗，{(rt.RetryAfter - now).TotalSeconds:0} 秒後重試";
            return;
        }

        if (mode == PowerLimitMode.Manual)
        {
            var desired = Math.Clamp(pc.LimitWatts ?? channel.DefaultWatts, channel.MinWatts, channel.MaxWatts);
            ApplyPowerLimit(rt, desired, now, "手動設定");
            rt.Status = $"固定上限 {desired:0} W";
            return;
        }

        var upper = Math.Clamp(pc.LimitWatts ?? channel.DefaultWatts, channel.MinWatts, channel.MaxWatts);
        var lower = Math.Clamp(pc.SmartMinWatts ?? Math.Round(channel.DefaultWatts * 0.65), channel.MinWatts, upper);
        var output = rt.Governor.Step(new GovernorInput
        {
            Dt = dt,
            CurrentLimit = rt.Commanded ?? channel.CurrentLimitWatts ?? upper,
            UpperLimit = upper,
            LowerLimit = lower,
            Band = pc.SmartBand,
            FansSaturated = FansSaturated(channel.Device, now, freshAge),
            ModelPowerCap = ModelPowerCap(channel.Device, now, freshAge),
            Constraints = GovernorConstraints(channel.Device, now, freshAge),
        });
        ApplyPowerLimit(rt, output.Limit, now, output.State);
        rt.Throttling = output.Throttling;
        rt.GoverningName = output.GoverningName;
        rt.Status = output.State;
    }

    private void ApplyPowerLimit(PowerLimitRuntime rt, double watts, DateTime now, string reason)
    {
        var channel = rt.Channel;
        watts = Math.Round(Math.Clamp(watts, channel.MinWatts, channel.MaxWatts));
        var reference = channel.CurrentLimitWatts ?? rt.Commanded;

        // 一個通道背後有多個上限時（CPU 的 STAPM／Fast／Slow）由通道自己判斷是否全部相符
        if (channel.IsAt(watts) ?? (reference is double r && Math.Abs(r - watts) < 1))
        {
            if (rt.Owned)
            {
                rt.Commanded = watts;
            }

            return;
        }

        if ((now - rt.LastWriteUtc).TotalSeconds < 2)
        {
            return;
        }

        try
        {
            if (!rt.Owned)
            {
                var restore = rt.RestoreWatts;
                _journal.Update(s => s.PowerLimitRestore[channel.Id] = restore);
            }

            channel.SetLimit(watts);
            _log.Info($"{channel.Name}：{reference?.ToString("0") ?? "?"} → {watts:0} W（{reason}）");
            rt.Owned = true;
            rt.Commanded = watts;
            rt.LastWriteUtc = now;
            rt.Failures = 0;
            rt.Error = null;
        }
        catch (Exception ex)
        {
            rt.Error = ex.Message;
            rt.LastWriteUtc = now;
            if (++rt.Failures >= MaxWriteFailures)
            {
                rt.Failures = 0;
                rt.RetryAfter = now + RetryDelay;
            }

            _log.Warn($"設定 {channel.Name} 失敗", ex);
        }
    }

    private void RestorePowerLimit(PowerLimitRuntime rt, DateTime now)
    {
        var channel = rt.Channel;
        try
        {
            if (channel.CanControl)
            {
                channel.Restore(rt.RestoreWatts);
                _log.Info($"{channel.Name} 已還原為 {rt.RestoreWatts:0} W");
            }

            rt.Owned = false;
            rt.Commanded = null;
            _journal.Update(s => s.PowerLimitRestore.Remove(channel.Id));
        }
        catch (Exception ex)
        {
            rt.Error = $"還原失敗：{ex.Message}";
            rt.RetryAfter = now + RetryDelay;
            _log.Warn($"還原 {channel.Name} 失敗", ex);
        }
    }

    /// <summary>功耗上限所在裝置要守的溫度角色。</summary>
    private static SensorRole[] GovernedRoles(Device device) => device.Kind switch
    {
        DeviceKind.Gpu => GpuRoles,
        DeviceKind.Cpu => CpuRoles,
        _ => Array.Empty<SensorRole>(),
    };

    private static SensorRole PowerRole(Device device) => device.Kind == DeviceKind.Cpu ? SensorRole.CpuPower : SensorRole.GpuPower;

    /// <summary>
    /// 負責冷卻某個裝置的風扇：裝置本身的風扇，加上冷卻角色涵蓋該裝置溫度的風扇
    /// （例如 AI X1 Pro 的 CPU 風扇在 EC〔主機板裝置〕上，但負責 CPU 裝置的溫度）。
    /// </summary>
    private IEnumerable<IFanChannel> CoolingFans(Device device)
    {
        var roles = GovernedRoles(device);
        return _hub.Fans.Where(f => f.Device == device || (f.CoolingRoles is { } cooling && cooling.Any(roles.Contains)));
    }

    /// <summary>功耗調節要守的溫度：負責這個裝置的智慧控溫風扇裡、屬於這個裝置的溫度條件；沒有就用預設目標。</summary>
    private List<GovernorConstraint> GovernorConstraints(Device device, DateTime now, TimeSpan freshAge)
    {
        var list = new List<GovernorConstraint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roles = GovernedRoles(device);
        foreach (var fan in CoolingFans(device))
        {
            if (_config.Fans.GetValueOrDefault(fan.Id) is not { Mode: FanControlMode.Smart } fc || !fan.CanControl)
            {
                continue;
            }

            foreach (var c in fc.Smart.Constraints)
            {
                var sensor = _hub.FindSensor(c.SensorId);

                // GPU 只看自己裝置上的溫度；CPU 溫度可能來自 EC（在主機板裝置上），角色相符即可
                if (!c.Enabled || sensor is null || !roles.Contains(c.Role) || (device.Kind == DeviceKind.Gpu && sensor.Device != device) || !seen.Add(sensor.Id))
                {
                    continue;
                }

                list.Add(new GovernorConstraint(c.Label ?? ConfigFactory.LabelFor(sensor), Fresh(sensor, now, freshAge), c.Target, c.Critical));
            }
        }

        if (list.Count == 0)
        {
            foreach (var role in roles)
            {
                if (device.FindByRole(role) is not { } sensor)
                {
                    continue;
                }

                var (target, critical) = SmartTuningTable.Targets(role, AcousticProfile.Balanced);
                list.Add(new GovernorConstraint(ConfigFactory.LabelFor(sensor), Fresh(sensor, now, freshAge), target, critical));
            }
        }

        return list;
    }

    /// <summary>風扇是否已無法再為這些溫度加速（全部風扇都飽和才算）。</summary>
    private bool FansSaturated(Device device, DateTime now, TimeSpan freshAge)
    {
        foreach (var fan in CoolingFans(device))
        {
            var mode = fan.CanControl ? _config.Fans.GetValueOrDefault(fan.Id)?.Mode ?? FanControlMode.Auto : FanControlMode.Auto;
            var rt = _fans.GetValueOrDefault(fan.Id);
            if (mode == FanControlMode.Smart && rt?.LastSmart is { AllStale: false } smart)
            {
                if (!smart.Saturated)
                {
                    return false;
                }

                continue;
            }

            if (mode is FanControlMode.Manual or FanControlMode.Curve)
            {
                continue; // 固定轉速或單一感測器曲線：不會為了這些溫度再加速
            }

            // 硬體自動：轉速還沒到頂就還有餘裕
            if (Fresh(fan.DutySensor, now, freshAge) is double duty && duty < fan.MaxPercent - 3)
            {
                return false;
            }
        }

        return true; // 沒有風扇（或無法得知）：只能靠降功耗
    }

    /// <summary>學習模型估計：風扇在使用者上限時，能把溫度維持在目標的最大功耗。</summary>
    private double? ModelPowerCap(Device device, DateTime now, TimeSpan freshAge)
    {
        double? cap = null;
        var roles = GovernedRoles(device);
        foreach (var fan in CoolingFans(device))
        {
            if (!_fans.TryGetValue(fan.Id, out var rt) || _config.Fans.GetValueOrDefault(fan.Id) is not { Mode: FanControlMode.Smart } fc)
            {
                continue;
            }

            var duty01 = Math.Clamp(fc.MaxPercent, 0, 100) / 100.0;
            foreach (var c in fc.Smart.Constraints)
            {
                // 只看這個裝置的溫度條件（同一顆風扇可能還顧別的熱源）
                if (!c.Enabled || !c.UseModel || !roles.Contains(c.Role) || rt.Smart.ModelFor(c.SensorId) is not { Confidence: >= 0.5 } model)
                {
                    continue;
                }

                var load = Fresh(_hub.FindSensor(c.LoadSensorId), now, freshAge) / 100.0 ?? 0;
                if (model.MaxPowerFor(load, duty01, c.Target - _config.AmbientTemperature) is double watts)
                {
                    cap = cap is null ? watts : Math.Min(cap.Value, watts);
                }
            }
        }

        return cap;
    }

    /// <summary>
    /// 系統總熱負載（所有 GPU＋CPU 功耗，平滑後）。機殼內空氣溫升約為「熱量 ÷ 風量」，
    /// 所以機殼風扇應該跟著熱量走，而不是等元件溫度升高後才反應。
    /// </summary>
    private void UpdateSystemHeat(double dt, DateTime now, TimeSpan freshAge)
    {
        double? total = null;
        foreach (var device in _hub.Registry.Devices)
        {
            var role = device.Kind switch
            {
                DeviceKind.Gpu => SensorRole.GpuPower,
                DeviceKind.Cpu => SensorRole.CpuPower,
                _ => SensorRole.None,
            };
            if (role != SensorRole.None && Fresh(device.FindByRole(role), now, freshAge) is double watts)
            {
                total = (total ?? 0) + Math.Max(0, watts);
            }
        }

        if (total is not double heat)
        {
            _systemHeat = null;
            return;
        }

        _systemHeat = _systemHeat is double previous
            ? previous + ((heat - previous) * (1 - Math.Exp(-dt / HeatSmoothingSeconds)))
            : heat;
    }

    private double HeatLoadFloor(double lo, double hi)
    {
        if (_systemHeat is not double heat)
        {
            return lo;
        }

        var ceiling = Math.Max(lo, Math.Min(hi, HeatAssistCeiling));
        var fraction = Math.Clamp((heat - HeatAssistStartWatts) / (HeatAssistFullWatts - HeatAssistStartWatts), 0, 1);
        return lo + ((ceiling - lo) * fraction);
    }

    /// <summary>
    /// 這顆風扇負責的裝置是否正被智慧功耗調節壓低功耗。顯示卡沒有負載時不算：上限還沒調回去也影響不到它，風扇不必吵。
    /// </summary>
    private bool IsPowerThrottled(IFanChannel fan, DateTime now, TimeSpan freshAge) =>
        _hub.PowerLimits.Any(p => _limits.TryGetValue(p.Id, out var rt) && rt.Throttling && CoolingFans(p.Device).Contains(fan)
            && (p.Device.Kind != DeviceKind.Gpu || GpuUnderLoad(p.Device, now, freshAge)));

    private PowerLimitRuntime LimitRuntimeFor(IPowerLimitChannel channel)
    {
        if (!_limits.TryGetValue(channel.Id, out var rt))
        {
            // 上次異常結束時記錄的原始值優先（此時硬體上可能還是被降過的值）
            var restore = _recoveredLimits.TryGetValue(channel.Id, out var recovered)
                ? recovered
                : channel.StartupLimitWatts ?? channel.DefaultWatts;
            rt = new PowerLimitRuntime(channel, restore);
            _limits[channel.Id] = rt;
        }

        rt.Channel = channel;
        return rt;
    }

    // ───────────────────────────── 效能模式 ─────────────────────────────

    private void ControlPowerMode(IPowerModeChannel channel, PowerModeRuntime rt, DateTime now)
    {
        var desired = _config.PowerModes.GetValueOrDefault(channel.Id);
        rt.Desired = desired;
        if (desired is null || !channel.Device.PollingEnabled)
        {
            if (rt.Managed && now >= rt.RetryAfter)
            {
                RestorePowerMode(rt, now);
            }

            rt.Applied = null;
            return;
        }

        if (!channel.CanControl)
        {
            rt.Error = "此裝置不支援切換（或尚未啟用控制）";
            return;
        }

        if (rt.Applied == desired || now < rt.RetryAfter)
        {
            return;
        }

        var option = channel.Options.FirstOrDefault(o => o.Key == desired);
        if (option is null)
        {
            rt.Error = $"未知的模式：{desired}";
            rt.Applied = desired;
            return;
        }

        try
        {
            if (!rt.Managed && rt.RestoreKey is string restore)
            {
                _journal.Update(s => s.PowerModeRestore[channel.Id] = restore);
            }

            if (channel.CurrentKey != desired)
            {
                channel.SetMode(desired);
                _log.Info($"{channel.Name} → {option.Name}");
            }

            rt.Applied = desired;
            rt.Managed = true;
            rt.Error = null;
        }
        catch (Exception ex)
        {
            rt.Error = ex.Message;
            rt.RetryAfter = now + RetryDelay;
            _log.Warn($"切換 {channel.Name} 失敗", ex);
        }
    }

    private void RestorePowerMode(PowerModeRuntime rt, DateTime now)
    {
        var channel = rt.Channel;
        try
        {
            if (rt.RestoreKey is string key && channel.CanControl && channel.CurrentKey != key)
            {
                channel.SetMode(key);
                _log.Info($"{channel.Name} 已還原為 {channel.Options.FirstOrDefault(o => o.Key == key)?.Name ?? key}");
            }

            rt.Managed = false;
            rt.Error = null;
            _journal.Update(s => s.PowerModeRestore.Remove(channel.Id));
        }
        catch (Exception ex)
        {
            rt.Error = $"還原失敗：{ex.Message}";
            rt.RetryAfter = now + RetryDelay;
            _log.Warn($"還原 {channel.Name} 失敗", ex);
        }
    }

    private PowerModeRuntime ModeRuntimeFor(IPowerModeChannel channel)
    {
        if (!_modes.TryGetValue(channel.Id, out var rt))
        {
            var restore = _recoveredModes.TryGetValue(channel.Id, out var recovered) ? recovered : channel.StartupKey;
            rt = new PowerModeRuntime(channel, restore);
            _modes[channel.Id] = rt;
        }

        rt.Channel = channel;
        return rt;
    }

    // ───────────────────────────── 警示 ─────────────────────────────

    private void EvaluateAlerts(double dt, DateTime now, TimeSpan freshAge)
    {
        _alerts.Advance(dt);

        if (now < _failSafeUntil)
        {
            _alerts.Raise(new EngineAlert("failsafe", AlertSeverity.Critical, "安全模式", "控制週期連續發生錯誤，所有風扇已暫時交還硬體控制，詳情請見記錄。", null));
        }

        foreach (var device in _hub.Registry.Devices)
        {
            if (device.PollingEnabled && device.Kind == DeviceKind.Gpu)
            {
                GpuAlerts(device, now, freshAge);
            }
        }

        foreach (var rt in _fans.Values)
        {
            FanAlerts(rt, dt, now, freshAge);
        }

        foreach (var rt in _limits.Values)
        {
            if (rt.Error is not null && rt.LastMode is not (null or PowerLimitMode.Unmanaged))
            {
                _alerts.Raise(new EngineAlert($"power-error:{rt.Channel.Id}", AlertSeverity.Warning, "功耗上限設定失敗", $"{rt.Channel.Name}：{rt.Error}", rt.Channel.Device.Id), stickySeconds: 30);
            }
        }

        foreach (var rt in _modes.Values)
        {
            if (rt.Error is not null && rt.Desired is not null)
            {
                _alerts.Raise(new EngineAlert($"mode-error:{rt.Channel.Id}", AlertSeverity.Warning, "效能模式切換失敗", $"{rt.Channel.Name}：{rt.Error}", rt.Channel.Device.Id), stickySeconds: 30);
            }
        }

        if (_hub.Providers.OfType<MsiEcProvider>().FirstOrDefault() is { } msi && msi.ExternalOverrides > _msiOverridesSeen)
        {
            _msiOverridesSeen = msi.ExternalOverrides;
            _alerts.Raise(
                new EngineAlert("msi-override", AlertSeverity.Warning, "其他程式改動了 EC 風扇設定", "偵測到 MSI Center（或其他程式）修改了 EC 風扇曲線，已重新套用。建議不要同時用 MSI Center 調整風扇。", "laptop:msi-ec"),
                stickySeconds: 120);
        }

        MemoryAlerts(now, freshAge);

        foreach (var provider in _hub.Providers.OfType<IProviderAlerts>())
        {
            try
            {
                foreach (var a in provider.Alerts)
                {
                    _alerts.Raise(a.Alert, stickySeconds: a.StickySeconds);
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"讀取 {((IHardwareProvider)provider).Name} 的警示失敗：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 記憶體模組（SPD）溫度：DDR5 模組過熱時會自行降頻（AI X1 Pro 的 SODIMM 約 81°C），
    /// 頻寬與 LLM 解碼速度會減半，所以在那之前就提醒。
    /// </summary>
    private void MemoryAlerts(DateTime now, TimeSpan freshAge)
    {
        Sensor? hottest = null;
        foreach (var sensor in _hub.Sensors)
        {
            if (sensor.Role == SensorRole.MemoryModuleTemperature && sensor.Device.PollingEnabled && sensor.IsFresh(now, freshAge)
                && sensor.Value is double v && v > (hottest?.Value ?? double.MinValue))
            {
                hottest = sensor;
            }
        }

        if (hottest?.Value is not double t || t < MemoryWarnTemperature)
        {
            return;
        }

        var label = $"{ConfigFactory.ShortDeviceName(hottest.Device)} {hottest.Name}";
        var hint = MemoryCoolingHint();
        if (t >= MemoryCriticalTemperature)
        {
            _alerts.Raise(
                new EngineAlert("memory-hot", AlertSeverity.Critical, "記憶體即將過熱降頻", $"{label} {t:0}°C，DDR5 模組約 81–85°C 會自行降頻，記憶體頻寬（與 LLM 解碼速度）會大幅下降。{hint}", hottest.Device.Id),
                holdSeconds: 3,
                stickySeconds: 15);
        }
        else
        {
            _alerts.Raise(
                new EngineAlert("memory-hot", AlertSeverity.Warning, "記憶體溫度偏高", $"{label} {t:0}°C，接近降頻溫度（約 81°C）。{hint}", hottest.Device.Id),
                holdSeconds: 10,
                stickySeconds: 30);
        }
    }

    private string MemoryCoolingHint()
    {
        var fan = _hub.Fans.FirstOrDefault(f => f.CoolingRoles?.Contains(SensorRole.MemoryModuleTemperature) == true);
        if (fan is null)
        {
            return "請改善進風或降低記憶體負載。";
        }

        var label = $"{ConfigFactory.ShortDeviceName(fan.Device)} {fan.Name}";
        if (!fan.CanControl)
        {
            return $"「{label}」目前無法由 FanCenter 控制（{fan.ReadOnlyReason ?? "僅監控"}）。";
        }

        return (_config.Fans.GetValueOrDefault(fan.Id)?.Mode ?? FanControlMode.Auto) switch
        {
            FanControlMode.Smart => $"「{label}」已在智慧控溫；仍偏高時可降低負載、CPU 功耗上限，或改善機身進風。",
            FanControlMode.Manual => $"「{label}」目前是固定轉速，建議改為智慧控溫，讓它依記憶體溫度自動加速。",
            _ => $"建議把「{label}」設為智慧控溫，讓它依記憶體溫度自動加速。",
        };
    }

    private void GpuAlerts(Device gpu, DateTime now, TimeSpan freshAge)
    {
        var name = ConfigFactory.ShortDeviceName(gpu);
        var hot = gpu.FindFreshByRole(SensorRole.GpuHotSpotTemperature, now, freshAge)?.Value;
        var core = gpu.FindFreshByRole(SensorRole.GpuCoreTemperature, now, freshAge)?.Value;
        var mem = gpu.FindFreshByRole(SensorRole.GpuMemoryTemperature, now, freshAge)?.Value;
        var load = gpu.FindFreshByRole(SensorRole.GpuLoad, now, freshAge)?.Value;

        // 與負載相關的警示要「確定有負載」才判斷：剛喚醒或讀不到負載時的數值不可靠
        if (hot is double h && core is double c && h - c >= 25 && load is >= 50)
        {
            _alerts.Raise(
                new EngineAlert($"gpu-delta:{gpu.Id}", AlertSeverity.Warning, "熱點溫差過大", $"{name} 熱點比核心高 {h - c:0}°C（一般約 10–20°C），可能是散熱膏乾裂或散熱器接觸不良。", gpu.Id),
                holdSeconds: 20,
                stickySeconds: 30);
        }

        if (mem is double m && m >= 106)
        {
            _alerts.Raise(
                new EngineAlert($"gpu-mem:{gpu.Id}", AlertSeverity.Critical, "記憶體接面過熱", $"{name} 記憶體接面 {m:0}°C，已接近 GDDR6X 的降頻溫度（約 110°C）。", gpu.Id),
                holdSeconds: 3);
        }
        else if (mem is double m2 && m2 >= 100)
        {
            _alerts.Raise(
                new EngineAlert($"gpu-mem:{gpu.Id}", AlertSeverity.Warning, "記憶體溫度偏高", $"{name} 記憶體接面 {m2:0}°C。長時間高於 100°C 會加速顯示記憶體老化，建議啟用智慧控溫與智慧功耗調節。", gpu.Id),
                holdSeconds: 10);
        }

        if (hot is double h2 && h2 >= 100)
        {
            _alerts.Raise(
                new EngineAlert($"gpu-hot:{gpu.Id}", AlertSeverity.Warning, "熱點溫度偏高", $"{name} 熱點 {h2:0}°C，接近降頻溫度。", gpu.Id),
                holdSeconds: 5);
        }

        if (gpu.FindFreshByRole(SensorRole.GpuThrottleReasons, now, freshAge)?.Value is double raw && raw >= 0)
        {
            var bits = (ulong)raw;

            // 筆電 GPU 閒置或剛從休眠喚醒時，驅動常態性帶著溫度降頻位元（平台溫度政策），確定有負載才發警示
            if (GpuThrottleReasonText.IsThermal(bits) && load is >= 30)
            {
                var temp = hot ?? core;
                var message = temp is < 75
                    ? $"{name} 在 {temp:0}°C 就被限制時脈（{GpuThrottleReasonText.Describe(bits)}），通常是筆電或驅動的溫度政策（如 WhisperMode、溫度目標），而非散熱不足。"
                    : $"{name} 正因溫度降低時脈（{GpuThrottleReasonText.Describe(bits)}）。";
                _alerts.Raise(
                    new EngineAlert($"gpu-throttle:{gpu.Id}", AlertSeverity.Warning, "GPU 溫度降頻", message, gpu.Id),
                    holdSeconds: 3,
                    stickySeconds: 10);
            }

            if ((bits & (ulong)GpuThrottleReason.HwPowerBrakeSlowdown) != 0)
            {
                _alerts.Raise(
                    new EngineAlert($"gpu-brake:{gpu.Id}", AlertSeverity.Warning, "GPU 電源煞車", $"{name} 的外部電源煞車訊號被觸發（電源供應不足或外接盒限制）。", gpu.Id),
                    holdSeconds: 2,
                    stickySeconds: 10);
            }
        }
    }

    private void FanAlerts(FanRuntime rt, double dt, DateTime now, TimeSpan freshAge)
    {
        var fan = rt.Channel;
        var label = $"{ConfigFactory.ShortDeviceName(fan.Device)} {fan.Name}";

        var rpm = Fresh(fan.RpmSensor, now, freshAge);
        rt.StallSeconds = rt.Owned && rt.LastWritten >= 40 && rpm < 100 ? rt.StallSeconds + dt : 0;
        if (rt.StallSeconds >= 10)
        {
            _alerts.Raise(new EngineAlert($"fan-stall:{fan.Id}", AlertSeverity.Critical, "風扇可能停轉", $"{label} 指令 {rt.LastWritten:0}% 但轉速只有 {rpm:0} RPM，請檢查風扇是否卡住或脫落。", fan.Device.Id), stickySeconds: 10);
        }

        if (rt.Emergency)
        {
            _alerts.Raise(new EngineAlert($"fan-emergency:{fan.Id}", AlertSeverity.Critical, "臨界溫度保護", $"{label}：{rt.Status}", fan.Device.Id), stickySeconds: 10);
        }

        if (rt.Error is not null)
        {
            _alerts.Raise(new EngineAlert($"fan-error:{fan.Id}", AlertSeverity.Warning, "風扇控制錯誤", $"{label}：{rt.Error}", fan.Device.Id), stickySeconds: 30);
        }

        if (rt.LostProtection is not null)
        {
            _alerts.Raise(new EngineAlert($"sensor-lost:{fan.Id}", AlertSeverity.Warning, "讀不到保護用的溫度", $"讀不到 {rt.LostProtection} 的溫度，{label} 先提高最低轉速。持續發生時請重新啟動 FanCenter，並檢查是否有其他程式同時存取感測器；裝置已經不提供這個溫度時，請在風扇頁停用這個條件。", fan.Device.Id), stickySeconds: 30);
        }

        // 風扇已到上限仍壓不住溫度：建議啟用智慧功耗調節（跟隨同組風扇到上限的由帶頭的風扇提醒，不重複）
        var governing = rt.LastSmart?.Constraints.FirstOrDefault(c => c.Governing);
        var infeasible = rt.LastSmart is { Saturated: true, Emergency: false } && !rt.Following && governing?.Temperature > governing?.Target + 2;
        rt.SaturatedSeconds = infeasible ? rt.SaturatedSeconds + dt : 0;
        if (rt.SaturatedSeconds < 60 || governing is null)
        {
            return;
        }

        var limit = _hub.PowerLimits.FirstOrDefault(p => p.CanControl && CoolingFans(p.Device).Contains(fan));
        if (limit is not null)
        {
            if ((_config.PowerLimits.GetValueOrDefault(limit.Id)?.Mode ?? PowerLimitMode.Unmanaged) != PowerLimitMode.Smart)
            {
                _alerts.Raise(
                    new EngineAlert($"fan-infeasible:{fan.Id}", AlertSeverity.Warning, "風扇已達上限仍高於目標", $"{governing.Name} {governing.Temperature:0}°C，目標 {governing.Target:0}°C。建議為「{limit.Name}」啟用智慧功耗調節：風扇到上限時自動微降功耗。", fan.Device.Id),
                    stickySeconds: 30);
            }
        }
        else
        {
            var maxPercent = _config.Fans.GetValueOrDefault(fan.Id)?.MaxPercent ?? 100;
            var hint = maxPercent < 100 ? "可提高最高轉速、放寬目標溫度或改善機殼進風。" : "可放寬目標溫度、降低負載或改善機殼進風。";
            _alerts.Raise(
                new EngineAlert($"fan-infeasible:{fan.Id}", AlertSeverity.Info, "風扇已達上限", $"{governing.Name} 仍高於目標 {governing.Target:0}°C。{hint}", fan.Device.Id),
                stickySeconds: 30);
        }
    }


    // ───────────────────────────── 其他 ─────────────────────────────

    private EngineSnapshot BuildSnapshot(DateTime now, double tickMilliseconds)
    {
        var freshAge = FreshAge;
        var sensors = new Dictionary<string, SensorSample>(StringComparer.OrdinalIgnoreCase);
        foreach (var sensor in _hub.Sensors)
        {
            sensors[sensor.Id] = new SensorSample(sensor.IsFresh(now, freshAge) ? sensor.Value : null, sensor.Min, sensor.Max);
        }

        var fans = new List<FanState>();
        foreach (var fan in _hub.Fans)
        {
            var rt = FanRuntimeFor(fan);
            fans.Add(new FanState(
                fan.Id,
                _config.Fans.GetValueOrDefault(fan.Id)?.Mode ?? FanControlMode.Auto,
                rt.Owned,
                rt.Owned ? rt.LastWritten : null,
                Fresh(fan.DutySensor, now, freshAge),
                Fresh(fan.RpmSensor, now, freshAge),
                rt.Emergency,
                rt.Status,
                rt.Error,
                rt.LastSmart,
                rt.Demand,
                rt.CurveInput,
                rt.Following));
        }

        var limits = new List<PowerLimitState>();
        foreach (var channel in _hub.PowerLimits)
        {
            var rt = LimitRuntimeFor(channel);
            limits.Add(new PowerLimitState(
                channel.Id,
                _config.PowerLimits.GetValueOrDefault(channel.Id)?.Mode ?? PowerLimitMode.Unmanaged,
                channel.CurrentLimitWatts ?? rt.Commanded,
                Fresh(channel.PowerSensor, now, freshAge),
                rt.Owned,
                rt.Throttling,
                rt.GoverningName,
                rt.Status,
                rt.Error));
        }

        var modes = new List<PowerModeState>();
        foreach (var channel in _hub.PowerModes)
        {
            var rt = ModeRuntimeFor(channel);
            modes.Add(new PowerModeState(channel.Id, channel.CurrentKey, rt.Desired, rt.Managed, rt.Error));
        }

        var simulation = _hub.Providers.OfType<SimulatedProvider>().FirstOrDefault();
        var phase = simulation is null ? null : (simulation.OverridePhase ?? simulation.CurrentPhase).Name;
        var syncs = _syncs.Values.Select(s => s.State).OfType<FanSyncState>().ToList();
        return new EngineSnapshot(now, tickMilliseconds, ++_sequence, _layout.Version, sensors, fans, limits, modes, _alerts.Active(), phase, syncs,
            _hub.Providers.OfType<IPowerEventSource>().FirstOrDefault(p => ((IHardwareProvider)p).IsActive)?.PowerEvents);
    }

    private void RecoverPreviousSession()
    {
        var previous = _journal.Previous;
        if (previous is null)
        {
            return;
        }

        _log.Warn("偵測到上次沒有正常結束，正在還原硬體設定…");
        foreach (var id in previous.OwnedFans)
        {
            if (_hub.FindFan(id) is not { } fan)
            {
                continue;
            }

            try
            {
                fan.Release();
                _log.Info($"已將 {fan.Name} 交還硬體控制");
            }
            catch (Exception ex)
            {
                _log.Warn($"交還風扇 {id} 失敗", ex);
            }
        }

        foreach (var (id, watts) in previous.PowerLimitRestore)
        {
            _recoveredLimits[id] = watts;
            if (_hub.FindPowerLimit(id) is not { CanControl: true } channel)
            {
                continue;
            }

            try
            {
                channel.Restore(watts);
                _log.Info($"已將 {channel.Name} 還原為 {watts:0} W");
            }
            catch (Exception ex)
            {
                _log.Warn($"還原 {channel.Name} 失敗", ex);
            }
        }

        foreach (var (id, key) in previous.PowerModeRestore)
        {
            _recoveredModes[id] = key;
            if (_hub.FindPowerMode(id) is not { CanControl: true } channel)
            {
                continue;
            }

            try
            {
                channel.SetMode(key);
                _log.Info($"已將 {channel.Name} 還原");
            }
            catch (Exception ex)
            {
                _log.Warn($"還原 {channel.Name} 失敗", ex);
            }
        }

        // MSI EC 的部分已由 MsiEcProvider 在開啟時處理
        _journal.ClearPrevious();
        _journal.Clear();
    }

    private void EnterFailSafe(DateTime now)
    {
        _failSafeUntil = now + FailSafeDuration;
        _log.Error("控制週期連續出錯，進入安全模式：所有風扇交還硬體控制 60 秒");
        foreach (var rt in _fans.Values)
        {
            ReleaseFan(rt, force: false);
            rt.LastMode = null;
        }
    }

    /// <summary>
    /// 為新發現的風扇與功耗通道建立預設設定（風扇維持自動，但預先填好智慧控溫條件）。
    /// 使用者還沒改過的預設設定，在之後出現新的溫度感測器時（例如稍後才偵測到的記憶體模組）補進條件。
    /// </summary>
    private bool EnsureConfigs()
    {
        var changed = false;
        foreach (var fan in _hub.Fans)
        {
            if (!_config.Fans.TryGetValue(fan.Id, out var existing))
            {
                var created = ConfigFactory.CreateDefault(fan, _hub.Registry);
                created.AutoGenerated = true;
                _config.Fans[fan.Id] = created;
                changed = true;
            }
            else if (existing.AutoGenerated)
            {
                var fresh = ConfigFactory.CreateDefault(fan, _hub.Registry);
                if (AddsSensors(existing, fresh))
                {
                    fresh.AutoGenerated = true;
                    _config.Fans[fan.Id] = fresh;
                    _log.Info($"{fan.Name}：偵測到新的溫度感測器，已更新預設的智慧控溫條件（{string.Join("、", fresh.Smart.Constraints.Select(c => c.Label ?? c.SensorId))}）");
                    changed = true;
                }
            }
        }

        foreach (var channel in _hub.PowerLimits)
        {
            if (channel.CanControl && !_config.PowerLimits.ContainsKey(channel.Id))
            {
                _config.PowerLimits[channel.Id] = new PowerLimitConfig();
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>新的預設條件是否只是「多了感測器」（不因為感測器暫時消失而刪掉條件）。</summary>
    private static bool AddsSensors(FanConfig existing, FanConfig fresh)
    {
        var old = existing.Smart.Constraints.Select(c => c.SensorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = fresh.Smart.Constraints.Select(c => c.SensorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return now.Count > old.Count && now.IsSupersetOf(old);
    }

    /// <summary>使用者改過的風扇設定不再是「自動產生的預設」，之後不會被自動調整。</summary>
    private static void MarkUserEdits(AppConfig before, AppConfig after)
    {
        foreach (var (id, fan) in after.Fans)
        {
            if (fan.AutoGenerated
                && (!before.Fans.TryGetValue(id, out var previous)
                    || JsonSerializer.Serialize(previous, AppConfig.JsonOptions) != JsonSerializer.Serialize(fan, AppConfig.JsonOptions)))
            {
                fan.AutoGenerated = false;
            }
        }
    }

    private void ApplyDisabledDevices()
    {
        var disabled = new HashSet<string>(_config.DisabledDevices, StringComparer.OrdinalIgnoreCase);
        foreach (var device in _hub.Registry.Devices)
        {
            device.PollingEnabled = !disabled.Contains(device.Id);
        }
    }

    private void OnConfigChanged()
    {
        ApplyDisabledDevices();
        PublishConfig();
    }

    private void PublishConfig()
    {
        var copy = _config.Clone();
        _publishedConfig = copy;
        SafeInvoke(ConfigChanged, copy);
    }

    private void MaybeSaveModels()
    {
        var nowMs = Environment.TickCount64;
        if (!_models.IsDirty || nowMs - _lastModelSave < 60_000)
        {
            return;
        }

        _lastModelSave = nowMs;
        try
        {
            _models.Save();
        }
        catch (Exception ex)
        {
            _log.Warn("儲存熱模型失敗", ex);
        }
    }

    private void Enqueue(Action action)
    {
        _commands.Enqueue(action);
        _wake.Set();
    }

    private void DrainCommands()
    {
        while (_commands.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _log.Error("執行控制命令失敗", ex);
            }
        }
    }

    private void SafeInvoke<T>(Action<T>? handler, T argument)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(argument);
        }
        catch (Exception ex)
        {
            _log.Warn("事件處理程序發生錯誤", ex);
        }
    }

    private static double? Fresh(Sensor? sensor, DateTime now, TimeSpan maxAge) =>
        sensor?.LastValid is double value && now - sensor.LastUpdateUtc <= maxAge ? value : null;

    private sealed class FanRuntime
    {
        public FanRuntime(IFanChannel channel, SmartFanController smart)
        {
            Channel = channel;
            Smart = smart;
        }

        public IFanChannel Channel { get; set; }

        public SmartFanController Smart { get; set; }

        public OutputShaper Shaper { get; } = new();

        public CurveEvaluator Curve { get; } = new();

        public string? CurveSensorId { get; set; }

        public FanControlMode? LastMode { get; set; }

        public SmartOutput? LastSmart { get; set; }

        public bool Owned { get; set; }

        public double? LastWritten { get; set; }

        public DateTime LastWriteUtc { get; set; }

        public int Failures { get; set; }

        public DateTime RetryAfter { get; set; }

        public bool Emergency { get; set; }

        public int HardLimitTicks { get; set; }

        public bool HardLimitLatched { get; set; }

        public string? HardLimitReason { get; set; }

        /// <summary>遺失的過熱保護溫度的名稱；null＝都正常。</summary>
        public string? LostProtection { get; set; }

        /// <summary>過熱保護溫度累計缺資料的秒數。</summary>
        public double MissingSeconds { get; set; }

        /// <summary>每個過熱保護溫度最後一次有讀值時需要的轉速（%），以及當時是否已到臨界或硬體極限。</summary>
        public Dictionary<string, (double Percent, bool AtLimit)> LastNeeds { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>過熱保護溫度連續正常的秒數。</summary>
        public double PresentSeconds { get; set; }

        public double? Demand { get; set; }

        /// <summary>這個週期只依自己的模式與條件算出的需求（不含雙風扇同步），供同組風扇跟隨。</summary>
        public double? OwnDemand { get; set; }

        /// <summary>這個週期的輸出是被雙風扇同步拉高的。</summary>
        public bool Following { get; set; }

        /// <summary>所在散熱模組正在雙風扇同步。</summary>
        public bool SyncActive { get; set; }

        /// <summary>雙風扇同步要求的最低轉速：同組其他風扇上一週期自己的需求中最高者。</summary>
        public double? SyncFloor { get; set; }

        public string? SyncLeader { get; set; }

        /// <summary>同步的種類（狀態文字用）：null＝筆電的雙風扇同步。</summary>
        public string? SyncLabel { get; set; }

        public double? CurveInput { get; set; }

        public string Status { get; set; } = "初始化中";

        public string? Error { get; set; }

        public string? LastLoggedError { get; set; }

        public double StallSeconds { get; set; }

        public double SaturatedSeconds { get; set; }
    }

    private sealed class FanSyncRuntime
    {
        public bool Active { get; set; }

        public double OverSeconds { get; set; }

        public double ClearSeconds { get; set; }

        public string? Reason { get; set; }

        public FanSyncState? State { get; set; }
    }

    private sealed class PowerLimitRuntime
    {
        public PowerLimitRuntime(IPowerLimitChannel channel, double restoreWatts)
        {
            Channel = channel;
            RestoreWatts = restoreWatts;
        }

        public IPowerLimitChannel Channel { get; set; }

        public double RestoreWatts { get; }

        public PowerGovernor Governor { get; set; } = new();

        public PowerLimitMode? LastMode { get; set; }

        public bool Owned { get; set; }

        public double? Commanded { get; set; }

        public DateTime LastWriteUtc { get; set; } = DateTime.MinValue;

        public DateTime RetryAfter { get; set; }

        public int Failures { get; set; }

        public bool Throttling { get; set; }

        public string? GoverningName { get; set; }

        public string Status { get; set; } = "初始化中";

        public string? Error { get; set; }
    }

    private sealed class PowerModeRuntime
    {
        public PowerModeRuntime(IPowerModeChannel channel, string? restoreKey)
        {
            Channel = channel;
            RestoreKey = restoreKey;
        }

        public IPowerModeChannel Channel { get; set; }

        public string? RestoreKey { get; }

        public string? Desired { get; set; }

        public string? Applied { get; set; }

        public bool Managed { get; set; }

        public DateTime RetryAfter { get; set; }

        public string? Error { get; set; }
    }
}

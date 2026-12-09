using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.Minisforum;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Amd;

/// <summary>
/// Ryzen AI 300（Strix Point）的 CPU 功耗上限。從 SMU 的 PM table 讀 STAPM／PPT Fast／PPT Slow 三個上限與目前值
/// （開頭六個浮點數），經 MP1 信箱指令 0x14／0x15／0x16（參數 mW）調整——只用這三個在 AI X1 Pro 驗證過的指令，
/// 範圍 15–75 W。
/// <para>
/// 設定不會保存：睡眠喚醒、重開機後回到 BIOS 的值，引擎發現不符會自動重設。第一次修改前記下原本的三個值
/// （同時寫進當機還原記錄），交還時還原各自的原值，而不是三個都設成同一個數字。
/// X1Pro-FanControl 在執行時只監看（見 <see cref="X1ProFanControlPeer"/>）。
/// </para>
/// </summary>
public sealed class RyzenSmuProvider : IHardwareProvider, IProviderAlerts
{
    internal const int StrixPointCodeName = 31;
    internal const uint CommandStapm = 0x14;
    internal const uint CommandFast = 0x15;
    internal const uint CommandSlow = 0x16;
    internal const double MinimumWatts = 15;

    /// <summary>驗證過的最高值（使用者自己在 UXTU 用的 75 W）；更高的沒測過，要調高先問使用者。</summary>
    internal const double VerifiedMaximumWatts = 75;

    /// <summary>已知的 PM table 版本（AI X1 Pro 是 0x5D0009）；不在其中就不讀也不寫。</summary>
    internal static readonly uint[] KnownPmTables = [0x5D0008, 0x5D0009, 0x5D000B];

    private const int MaxUnconfirmedWrites = 3;
    private static readonly TimeSpan ResumeGap = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OwnWriteGrace = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PeerInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan OverrideAlertDuration = TimeSpan.FromMinutes(2);
    private static readonly string[] SensorKeys = ["stapm-limit", "stapm", "fast-limit", "fast", "slow-limit", "slow"];
    private static readonly string[] SensorNames =
    [
        "STAPM 上限 (SMU)",
        "STAPM 功耗・長時間平均 (SMU)",
        "PPT Fast 上限 (SMU)",
        "PPT Fast 功耗・瞬間 (SMU)",
        "PPT Slow 上限 (SMU)",
        "PPT Slow 功耗・短時間平均 (SMU)",
    ];

    private readonly ILogSink _log;
    private readonly RecoveryJournal? _journal;
    private readonly bool _allowControl;
    private readonly X1ProFanControlPeer _peer;
    private readonly Func<IRyzenSmu>? _factory;
    private readonly Sensor?[] _sensors = new Sensor?[6];
    private IRyzenSmu? _smu;
    private HardwareRegistry? _registry;
    private Device? _cpu;
    private SmuLimits? _current;
    private SmuLimits _baseline;
    private bool _baselineFrozen;
    private bool _journaled;
    private SmuLimits? _desired;
    private SmuLimits? _overrideSeen;
    private int _unconfirmedWrites;
    private int _badReads;
    private bool _peerRunning;
    private DateTime _lastPeerCheck = DateTime.MinValue;
    private DateTime _lastUpdate = DateTime.MinValue;
    private DateTime _lastWrite = DateTime.MinValue;
    private DateTime _lastOverride = DateTime.MinValue;
    private string _overrideText = string.Empty;
    private string _status = "尚未啟動";
    private uint _pmTableVersion;

    public RyzenSmuProvider(ILogSink log, RecoveryJournal? journal, bool allowControl, X1ProFanControlPeer peer)
    {
        _log = log;
        _journal = journal;
        _allowControl = allowControl;
        _peer = peer;
    }

    /// <summary>測試用：注入 SMU，略過 CPU 廠牌檢查。</summary>
    internal RyzenSmuProvider(ILogSink log, RecoveryJournal? journal, bool allowControl, X1ProFanControlPeer peer, Func<IRyzenSmu> factory)
        : this(log, journal, allowControl, peer)
    {
        _factory = factory;
    }

    public string Name => "Ryzen SMU";

    public string Status => _status;

    public bool IsActive => _smu is not null && _cpu is not null;

    /// <summary>偵測到功耗上限被其他程式改掉的次數（不含睡眠喚醒後的重設）。</summary>
    public int ExternalOverrides { get; private set; }

    internal SmuLimits? CurrentLimits => _current;

    internal SmuLimits Baseline => _baseline;

    public void Open(HardwareRegistry registry)
    {
        _registry = registry;
        var cpu = registry.OfKind(DeviceKind.Cpu).FirstOrDefault(IsAmd);
        if (_factory is null && cpu is null)
        {
            _status = "不是 AMD Ryzen CPU（或 LibreHardwareMonitor 沒有偵測到 CPU）";
            return;
        }

        try
        {
            _smu = _factory?.Invoke() ?? PawnIoRyzenSmu.Open();
            if (_smu.CodeName != StrixPointCodeName)
            {
                Close($"目前只支援 Ryzen AI 300 系列（Strix Point），這顆 CPU 的代號編號是 {_smu.CodeName}");
                return;
            }

            _pmTableVersion = _smu.ResolvePmTable();
            if (!KnownPmTables.Contains(_pmTableVersion))
            {
                Close($"PM table 版本 0x{_pmTableVersion:X6} 不在已驗證的版本內，不讀也不寫");
                return;
            }

            if (ReadTable() is not { } table)
            {
                Close("PM table 讀不到合理的功耗上限，不讀也不寫");
                return;
            }

            _cpu = cpu ?? registry.GetOrAdd("cpu:ryzen-smu#0", "AMD Ryzen", DeviceKind.Cpu);
            for (var i = 0; i < SensorKeys.Length; i++)
            {
                var sensor = new Sensor($"{_cpu.Id}/smu/{SensorKeys[i]}", SensorNames[i], SensorKind.Power, _cpu, Name);
                _cpu.Sensors.Add(sensor);
                _sensors[i] = sensor;
            }

            var now = DateTime.UtcNow;
            SetSensors(table, now);
            _current = LimitsOf(table);

            // 上次沒有正常結束：記錄裡的才是 FanCenter 修改前的原值（硬體上可能還是被改過的值）
            if (SmuLimits.From(_journal?.Previous?.SmuLimits) is { } recovered)
            {
                _baseline = recovered;
                _baselineFrozen = true;
                _log.Info($"[{Name}] 上次沒有正常結束：CPU 功耗上限的原值是 {recovered}（目前 {_current}）");
            }
            else
            {
                _baseline = _current.Value;
            }

            _cpu.PowerLimits.Add(new CpuPowerLimitChannel(this, _cpu, _sensors[3]));
            _peerRunning = _peer.IsRunning();
            _lastPeerCheck = now;
            registry.MarkChanged();
            _status = BuildStatus();
        }
        catch (Exception ex) when (ex is HardwareException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            Close($"無法存取 SMU：{ex.Message}");
            _log.Debug($"[{Name}] {_status}");
        }
    }

    private static bool IsAmd(Device device) =>
        device.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || device.Name.Contains("Ryzen", StringComparison.OrdinalIgnoreCase);

    private void Close(string status)
    {
        _status = status;
        _smu?.Dispose();
        _smu = null;
    }

    public void Update(DateTime nowUtc)
    {
        if (_smu is null || _cpu is null || !_cpu.PollingEnabled)
        {
            return;
        }

        var resumed = _lastUpdate != DateTime.MinValue && nowUtc - _lastUpdate > ResumeGap;
        _lastUpdate = nowUtc;
        if (nowUtc - _lastPeerCheck >= PeerInterval || resumed)
        {
            _lastPeerCheck = nowUtc;
            SetPeerRunning(_peer.IsRunning());
        }

        if (ReadTable() is not { } table)
        {
            if (++_badReads == 5)
            {
                _log.Warn($"[{Name}] PM table 連續 {_badReads} 次讀到不合理的值");
            }

            SetSensors(null, nowUtc);
            return;
        }

        _badReads = 0;
        SetSensors(table, nowUtc);
        var current = LimitsOf(table);
        _current = current;
        if (!_baselineFrozen)
        {
            _baseline = current; // 還沒修改過：原值跟著目前的值（例如使用者自己用 UXTU 改過）
        }

        if (_desired is not { } desired)
        {
            return;
        }

        if (current.Matches(desired))
        {
            _unconfirmedWrites = 0;
            _overrideSeen = null;
            return;
        }

        // 剛寫入（PM table 可能還沒更新），或這次寫入還沒確認過（交給引擎重試，連續失敗由 SetLimit 回報）
        if (nowUtc - _lastWrite <= OwnWriteGrace || _unconfirmedWrites > 0)
        {
            return;
        }

        if (resumed)
        {
            _log.Info($"[{Name}] 睡眠喚醒後 CPU 功耗上限回到 {current}，重新套用 {desired}");
            return;
        }

        if (_overrideSeen is { } seen && seen.Matches(current))
        {
            return;
        }

        _overrideSeen = current;
        ExternalOverrides++;
        _lastOverride = nowUtc;
        _overrideText = $"CPU 功耗上限被改成 {current}";
        _log.Warn($"[{Name}] 偵測到{_overrideText}（UXTU 或其他工具），重新套用 {desired}");
    }

    private float[]? ReadTable()
    {
        // PM table 剛更新時偶爾會讀到亂數（X1Pro-FanControl 實測），檢查範圍並重試
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var table = _smu!.ReadPmTable(SensorKeys.Length);
            if (IsPlausible(table))
            {
                return table;
            }
        }

        return null;
    }

    internal static bool IsPlausible(float[] table) =>
        table.Length >= 6
        && table.Take(6).All(v => float.IsFinite(v) && v is >= 0 and <= 300)
        && table[0] >= 1 && table[2] >= 1 && table[4] >= 1;

    private static SmuLimits LimitsOf(float[] table) => new(Math.Round(table[0], 2), Math.Round(table[2], 2), Math.Round(table[4], 2));

    private void SetSensors(float[]? table, DateTime nowUtc)
    {
        for (var i = 0; i < _sensors.Length; i++)
        {
            _sensors[i]?.SetValue(table is null ? null : table[i], nowUtc);
        }
    }

    // ───────────────────────────── 寫入（由功耗通道在控制執行緒呼叫） ─────────────────────────────

    private bool CanWrite => _smu is not null && _allowControl && !_peerRunning;

    private string? ReadOnlyReason =>
        _smu is null ? "無法存取 SMU。"
        : !_allowControl ? "已在「設定 › 進階」關閉 CPU 功耗上限調整（Ryzen SMU），只顯示讀數（重新啟動 FanCenter 後生效）。"
        : _peerRunning ? "X1Pro-FanControl 正在執行，CPU 功耗上限交給它管理，FanCenter 只監看。"
        : null;

    private double MaxWatts => Math.Max(VerifiedMaximumWatts, Math.Round(_baseline.Max));

    private SmuLimits TargetFor(double watts) => SmuLimits.Map(Math.Clamp(watts, MinimumWatts, MaxWatts), _baseline);

    private void Apply(double watts)
    {
        if (!CanWrite)
        {
            throw new HardwareException(ReadOnlyReason ?? "目前不能調整 CPU 功耗上限");
        }

        if (!_peer.TryAcquire(this))
        {
            SetPeerRunning(true);
            throw new HardwareException("X1Pro-FanControl 正在執行，CPU 功耗上限交給它管理");
        }

        if (!_journaled)
        {
            // 第一次修改：先把原值記下來（當機後下次啟動靠它還原三個各自的值）。
            // 原值可能已經在開啟時從上次的還原記錄取回（凍結），但引擎還原完會清掉記錄，所以這裡一律重寫一次
            _baselineFrozen = true;
            _journaled = true;
            var original = _baseline.ToArray();
            _journal?.Update(s => s.SmuLimits ??= original);
        }

        var target = TargetFor(watts);
        if (_desired is { } previous && previous.Matches(target) && _unconfirmedWrites >= MaxUnconfirmedWrites)
        {
            _unconfirmedWrites = 0;
            throw new HardwareException($"SMU 接受了指令，但讀回的上限一直是 {_current}，不是 {target}");
        }

        _desired = target;
        Send(target);
    }

    private void Restore(double watts)
    {
        var target = _baselineFrozen ? _baseline : TargetFor(watts);
        if (CanWrite && !(_current is { } current && current.Matches(target)))
        {
            Send(target);
            _log.Info($"[{Name}] CPU 功耗上限已還原為 {target}");
        }

        _desired = null;
        _baselineFrozen = false;
        _journaled = false;
        _unconfirmedWrites = 0;
        _overrideSeen = null;
        _journal?.Update(s => s.SmuLimits = null);
        _peer.Release(this);
    }

    private void Send(SmuLimits target)
    {
        uint[] commands = [CommandStapm, CommandFast, CommandSlow];
        for (var i = 0; i < commands.Length; i++)
        {
            var milliwatts = (uint)Math.Round(target[i] * 1000);
            var response = _smu!.SendMp1(commands[i], milliwatts);
            if (response != 1)
            {
                throw new HardwareException(response == 0
                    ? "SMU 忙碌中（其他程式正在送指令），稍後重試"
                    : $"SMU 拒絕指令 0x{commands[i]:X2}（回應 0x{response:X2}）");
            }
        }

        _lastWrite = _lastUpdate == DateTime.MinValue ? DateTime.UtcNow : _lastUpdate;
        _unconfirmedWrites++;
        _overrideSeen = null;
    }

    private void SetPeerRunning(bool running)
    {
        if (running == _peerRunning)
        {
            return;
        }

        _peerRunning = running;
        _log.Info(running
            ? $"[{Name}] X1Pro-FanControl 正在執行：CPU 功耗上限交給它管理，FanCenter 只監看"
            : $"[{Name}] X1Pro-FanControl 已結束：FanCenter 可以調整 CPU 功耗上限");
        _registry?.MarkChanged();
        _status = BuildStatus();
    }

    public IEnumerable<ProviderAlert> Alerts
    {
        get
        {
            if (_cpu is not null && _lastUpdate - _lastOverride < OverrideAlertDuration)
            {
                yield return new ProviderAlert(
                    new EngineAlert("smu-override", AlertSeverity.Warning, "其他程式改動了 CPU 功耗上限",
                        $"{_overrideText}，FanCenter 已重新套用。請不要同時用 UXTU（含它的自動重新套用）或其他工具調整功耗上限，否則兩邊會一直互相覆蓋。", _cpu.Id),
                    StickySeconds: 10);
            }
        }
    }

    private string BuildStatus()
    {
        var control = !_allowControl ? "僅監控（已在設定關閉）"
            : _peerRunning ? "X1Pro-FanControl 執行中，僅監控"
            : "可調整 15–75 W";
        return $"Strix Point · PM table 0x{_pmTableVersion:X6} · 目前上限 {_current} · {control}";
    }

    public void Dispose()
    {
        // 不在這裡還原：正常結束由引擎依「結束時還原功耗設定」處理；使用者選擇保留時就保留
        _peer.Release(this);
        _smu?.Dispose();
        _smu = null;
    }

    private sealed class CpuPowerLimitChannel : IPowerLimitChannel
    {
        private readonly RyzenSmuProvider _owner;

        public CpuPowerLimitChannel(RyzenSmuProvider owner, Device device, Sensor? power)
        {
            _owner = owner;
            Device = device;
            PowerSensor = power;
        }

        public string Id => $"{Device.Id}/power-limit";

        public string Name => "CPU 功耗上限（STAPM／Fast／Slow）";

        public Device Device { get; }

        public bool CanControl => _owner.CanWrite;

        public double MinWatts => MinimumWatts;

        public double MaxWatts => _owner.MaxWatts;

        public double DefaultWatts => Math.Round(_owner._baseline.Max);

        public double? CurrentLimitWatts => _owner._current?.Max;

        public double? StartupLimitWatts => Math.Round(_owner._baseline.Max);

        public Sensor? PowerSensor { get; }

        // 版面資訊只在硬體結構改變時建立一次，所以這裡不放會變動的數值（三個上限的即時值在「感測器」頁的 SMU 讀數）
        public string? Description =>
            "三個上限一起調整：STAPM（長時間平均）、PPT Fast（瞬間）、PPT Slow（短時間平均），與 UXTU、RyzenAdj 相同的 SMU 指令。"
            + "設定值不高於原本的最大值時，每個上限都不超過設定值、原本較低的維持不變；高於原本的最大值時三個都設成設定值（最高 75 W）。"
            + "交還時三個上限各自還原成原本的值。睡眠喚醒後 SMU 會回到 BIOS 的值，FanCenter 會自動重新套用。";

        public string? ReadOnlyReason => _owner.ReadOnlyReason;

        public bool? IsAt(double watts) => _owner._current is { } current ? current.Matches(_owner.TargetFor(watts)) : null;

        public void SetLimit(double watts) => _owner.Apply(watts);

        public void Restore(double watts) => _owner.Restore(watts);
    }
}

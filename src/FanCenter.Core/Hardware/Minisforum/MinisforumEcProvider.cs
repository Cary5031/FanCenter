using System.Management;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.PawnIO;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Minisforum;

/// <summary>
/// Minisforum AI X1 Pro 的嵌入式控制器：EC 溫度（CPU、主機板熱敏電阻）、兩張風扇轉速表的讀寫。
/// <list type="bullet">
/// <item>副風扇（吹記憶體與 SSD）：四段寫成同一個值，FanCenter 完整控制 14–100%。</item>
/// <item>主風扇（CPU）：寫「保底」——每段 max(BIOS 預設, 指令)，選段仍由 EC 依 CPU 溫度做，只會調高。</item>
/// </list>
/// <para>
/// 安全措施：只在主機板是 F8BAC、門檻溫度簽章與已知配置相符時寫入；只寫已驗證的轉速位元組；
/// 每次寫入都讀回確認；每 5 秒讀回一次，被重設（睡眠喚醒）或被其他程式改掉就重新套用並提示；
/// 交還控制時寫回 BIOS 預設。和 X1Pro-FanControl 協調（見 <see cref="X1ProFanControlPeer"/>）：
/// 它在執行時 FanCenter 只監看；FanCenter 改寫轉速表期間持有它的鎖，它就不會同時啟動來搶。
/// 這台機器讀不到風扇轉速，風扇有沒有反應只有耳朵能確認。
/// </para>
/// </summary>
public sealed class MinisforumEcProvider : IHardwareProvider, IProviderAlerts
{
    private static readonly TimeSpan TableInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SignatureInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PeerInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ResumeGap = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OwnWriteGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OverrideAlertSeconds = TimeSpan.FromMinutes(2);

    private readonly ILogSink _log;
    private readonly bool _allowControl;
    private readonly X1ProFanControlPeer _peer;
    private readonly Func<IEmbeddedController>? _ecFactory;
    private readonly TableState _aux = new(X1ProEc.Aux);
    private readonly TableState _main = new(X1ProEc.Main);
    private IEmbeddedController? _ec;
    private HardwareRegistry? _registry;
    private Device? _device;
    private Sensor? _cpuTemp;
    private Sensor? _systemTemp;
    private Sensor? _unknown04;
    private Sensor? _unknown06;
    private Sensor? _auxDuty;
    private Sensor? _mainDuty;
    private bool _peerRunning;
    private DateTime _lastPeerCheck = DateTime.MinValue;
    private DateTime _lastTables = DateTime.MinValue;
    private DateTime _lastSignatures = DateTime.MinValue;
    private DateTime _lastUpdate = DateTime.MinValue;
    private DateTime _lastOverride = DateTime.MinValue;
    private string _lastOverrideText = string.Empty;
    private string _status = "尚未啟動";

    public MinisforumEcProvider(ILogSink log, bool allowControl, X1ProFanControlPeer peer)
    {
        _log = log;
        _allowControl = allowControl;
        _peer = peer;
    }

    /// <summary>測試用：注入 EC，略過主機板偵測。</summary>
    internal MinisforumEcProvider(ILogSink log, bool allowControl, X1ProFanControlPeer peer, Func<IEmbeddedController> ecFactory)
        : this(log, allowControl, peer)
    {
        _ecFactory = ecFactory;
    }

    public string Name => "Minisforum EC";

    public string Status => _status;

    public bool IsActive => _ec is not null && _device is not null;

    /// <summary>偵測到轉速表被其他程式改掉的次數（不含睡眠喚醒後的重設）。</summary>
    public int ExternalOverrides { get; private set; }

    internal bool PeerRunning => _peerRunning;

    public void Open(HardwareRegistry registry)
    {
        _registry = registry;
        string board, bios;
        if (_ecFactory is null)
        {
            (board, bios) = ReadBoard();
            if (!string.Equals(board, X1ProEc.Board, StringComparison.OrdinalIgnoreCase))
            {
                _status = board.Length == 0 ? "非 Minisforum AI X1 Pro" : $"非 Minisforum AI X1 Pro（主機板 {board}）";
                return;
            }
        }
        else
        {
            (board, bios) = (X1ProEc.Board, "測試");
        }

        try
        {
            _ec = _ecFactory?.Invoke() ?? AcpiEmbeddedController.Open();
        }
        catch (Exception ex) when (ex is HardwareException or UnauthorizedAccessException or IOException)
        {
            _status = $"無法存取 EC：{ex.Message}";
            _log.Warn($"[{Name}] {_status}");
            return;
        }

        CheckSignature(_aux);
        CheckSignature(_main);

        _device = registry.GetOrAdd("mb:" + DeviceKeys.Slug(board), board, DeviceKind.Motherboard);
        _device.Name = "Minisforum AI X1 Pro";
        _device.Detail = $"主機板 {board} · BIOS {bios} · ACPI EC";
        _cpuTemp = Add("ec/cpu-temp", "CPU 溫度 (EC)", SensorKind.Temperature, SensorRole.CpuTemperature, 6);
        _systemTemp = Add("ec/system-temp", "主機板溫度 (EC 熱敏電阻)", SensorKind.Temperature, SensorRole.SystemTemperature, 2);
        _unknown04 = Add("ec/0x04", "EC 0x04（用途未確認）", SensorKind.Temperature, SensorRole.None, 10);
        _unknown06 = Add("ec/0x06", "EC 0x06（用途未確認）", SensorKind.Temperature, SensorRole.None, 10);
        _mainDuty = Add("ec/cpu-fan-duty", "主風扇轉速 (EC 轉速表)", SensorKind.Control, SensorRole.None, 10);
        _auxDuty = Add("ec/aux-fan-duty", "副風扇轉速 (EC 轉速表)", SensorKind.Control, SensorRole.None, 10);
        _main.Channel = new MainFanChannel(this, _device, _mainDuty);
        _aux.Channel = new AuxFanChannel(this, _device, _auxDuty);
        _device.Fans.Add(_main.Channel);
        _device.Fans.Add(_aux.Channel);

        _peerRunning = _peer.IsRunning();
        _lastPeerCheck = DateTime.UtcNow;
        registry.MarkChanged();

        try
        {
            Update(DateTime.UtcNow);
        }
        catch (HardwareException ex)
        {
            _log.Warn($"[{Name}] 第一次讀取 EC 失敗", ex);
        }

        _status = BuildStatus();
        foreach (var state in new[] { _main, _aux })
        {
            if (state.Current is { } current && !state.Table.IsDefault(current))
            {
                _log.Info($"[{Name}] {state.Table.Name}轉速表目前是 {EcFanTable.Format(current)}（不是 BIOS 預設 {EcFanTable.Format(state.Table.DefaultDuties)}）");
            }
        }
    }

    private Sensor Add(string key, string name, SensorKind kind, SensorRole role, int priority)
    {
        var sensor = new Sensor($"{_device!.Id}/{key}", name, kind, _device, Name)
        {
            Role = role,
            RolePriority = priority,
        };
        _device.Sensors.Add(sensor);
        return sensor;
    }

    public void Update(DateTime nowUtc)
    {
        if (_ec is null || _device is null || !_device.PollingEnabled)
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

        var temps = _ec.Read([X1ProEc.Unknown04, X1ProEc.SystemTemperature, X1ProEc.Unknown06, X1ProEc.CpuTemperature]);
        _unknown04!.SetValue(X1ProEc.ValidTemperature(temps[0]), nowUtc);
        _systemTemp!.SetValue(X1ProEc.ValidTemperature(temps[1]), nowUtc);
        _unknown06!.SetValue(X1ProEc.ValidTemperature(temps[2]), nowUtc);
        _cpuTemp!.SetValue(X1ProEc.ValidTemperature(temps[3]), nowUtc);

        if (nowUtc - _lastTables >= TableInterval || resumed)
        {
            _lastTables = nowUtc;
            ReadTables(nowUtc, resumed);
        }

        _mainDuty!.SetValue(EstimateDuty(_main, _cpuTemp.Value), nowUtc);
        _auxDuty!.SetValue(EstimateDuty(_aux, _systemTemp.Value), nowUtc);
    }

    /// <summary>
    /// 風扇目前的轉速（%）。四段相同時就是那個值；不同時（BIOS 預設表、主風扇保底）依 EC 選段用的溫度推估在哪一段。
    /// </summary>
    private static double? EstimateDuty(TableState state, double? selectorTemperature)
    {
        if (state.Current is not { } current)
        {
            return null;
        }

        if (current.All(d => d == current[0]))
        {
            return current[0];
        }

        return selectorTemperature is double t ? current[state.Table.Segment(t)] : null;
    }

    private void ReadTables(DateTime nowUtc, bool resumed)
    {
        // 門檻溫度（簽章）只會隨 BIOS 改變：每分鐘、睡眠喚醒後、要重新套用轉速表之前才讀。
        // EC 的每一筆交易都可能和作業系統的 ACPI EC 驅動交錯，能少讀就少讀。
        var checkSignatures = nowUtc - _lastSignatures >= SignatureInterval || resumed;
        if (checkSignatures)
        {
            _lastSignatures = nowUtc;
        }

        foreach (var state in new[] { _main, _aux })
        {
            var table = state.Table;
            var duties = _ec!.Read(table.DutyRegisters);
            if (checkSignatures)
            {
                VerifySignature(state);
            }

            state.Current = duties;
            state.CurrentUtc = nowUtc;
            if (state.Desired is not { } desired || duties.AsSpan().SequenceEqual(desired) || !CanWrite(state))
            {
                continue;
            }

            // 和要求的不同：再讀一次確認。和作業系統的 ACPI EC 驅動交錯時偶爾會讀錯一個位元組，不要因此誤判成被改掉
            duties = _ec.Read(table.DutyRegisters);
            state.Current = duties;
            if (duties.AsSpan().SequenceEqual(desired))
            {
                continue;
            }

            // 真的被改掉了：重新套用前先確認門檻溫度仍是已知配置
            if (!checkSignatures)
            {
                VerifySignature(state);
                if (!CanWrite(state))
                {
                    continue;
                }
            }

            if (!resumed && nowUtc - state.LastWriteUtc > OwnWriteGrace)
            {
                ExternalOverrides++;
                _lastOverride = nowUtc;
                _lastOverrideText = $"{table.Name}轉速表被改成 {EcFanTable.Format(duties)}";
                _log.Warn($"[{Name}] 偵測到{_lastOverrideText}（其他程式或睡眠喚醒），重新套用 {EcFanTable.Format(desired)}");
            }
            else if (resumed)
            {
                _log.Info($"[{Name}] 睡眠喚醒後{table.Name}轉速表回到 {EcFanTable.Format(duties)}，重新套用 {EcFanTable.Format(desired)}");
            }

            WriteTable(state, desired, nowUtc);
        }
    }

    /// <summary>執行中確認門檻溫度仍是已知配置；不符（再讀一次確認）就停止寫入這張表。</summary>
    private void VerifySignature(TableState state)
    {
        var table = state.Table;
        if (!state.SignatureOk || table.MatchesSignature(_ec!.Read(table.SignatureRegisters)))
        {
            return;
        }

        // 偶爾會和作業系統的 EC 存取交錯而讀錯：再讀一次確認才停用
        var again = _ec.Read(table.SignatureRegisters);
        if (table.MatchesSignature(again))
        {
            return;
        }

        state.SignatureOk = false;
        state.SignatureProblem = $"EC 的{table.Name}門檻溫度在執行中變成 [{string.Join(",", again)}]，和已知配置不同，已停止寫入。";
        state.Desired = null;
        _log.Error($"[{Name}] {state.SignatureProblem}");
        _registry?.MarkChanged();
        _status = BuildStatus();
    }

    // ───────────────────────────── 寫入（由風扇通道在控制執行緒呼叫） ─────────────────────────────

    private bool CanWrite(TableState state) => _ec is not null && _allowControl && state.SignatureOk && !_peerRunning;

    private string? ReadOnlyReason(TableState state) =>
        _ec is null ? "無法存取 EC。"
        : !_allowControl ? "已在「設定 › 進階」關閉 Minisforum EC 風扇控制，只顯示溫度與轉速表（重新啟動 FanCenter 後生效）。"
        : !state.SignatureOk ? state.SignatureProblem
        : _peerRunning ? "X1Pro-FanControl 正在控制風扇，FanCenter 只監看。結束它（或停用它的登入工作排程）後就能由 FanCenter 控制。"
        : null;

    private void Apply(TableState state, byte[] duties)
    {
        if (!CanWrite(state))
        {
            throw new HardwareException(ReadOnlyReason(state) ?? "這個風扇目前不能控制");
        }

        if (state.Desired is null)
        {
            AcquirePeerLock();
        }

        state.Desired = duties;
        var now = _lastUpdate == DateTime.MinValue ? DateTime.UtcNow : _lastUpdate;
        if (state.Current is { } current && current.AsSpan().SequenceEqual(duties) && now - state.CurrentUtc < TableInterval)
        {
            return;
        }

        WriteTable(state, duties, now);
    }

    private void Release(TableState state)
    {
        var wasOverriding = state.Desired is not null;
        state.Desired = null;
        try
        {
            // X1Pro-FanControl 在執行時轉速表是它的，不寫回預設；簽章不符或關閉控制時本來就不寫
            if (_ec is null || !_allowControl || !state.SignatureOk || _peerRunning)
            {
                return;
            }

            var now = _lastUpdate == DateTime.MinValue ? DateTime.UtcNow : _lastUpdate;
            if (state.Current is { } current && state.Table.IsDefault(current) && now - state.CurrentUtc < TableInterval && !wasOverriding)
            {
                return;
            }

            WriteTable(state, state.Table.DefaultDuties, now);
            if (wasOverriding)
            {
                _log.Info($"[{Name}] {state.Table.Name}轉速表已寫回 BIOS 預設 {EcFanTable.Format(state.Table.DefaultDuties)}");
            }
        }
        finally
        {
            if (_aux.Desired is null && _main.Desired is null)
            {
                ReleasePeerLock();
            }
        }
    }

    private void WriteTable(TableState state, byte[] duties, DateTime nowUtc)
    {
        var registers = state.Table.DutyRegisters;
        var writes = registers.Select((r, i) => (r, duties[i])).ToArray();
        byte[] readBack = [];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _ec!.Write(writes);
            readBack = _ec.Read(registers);
            state.Current = readBack;
            state.CurrentUtc = nowUtc;
            state.LastWriteUtc = nowUtc;
            if (readBack.AsSpan().SequenceEqual(duties))
            {
                return;
            }
        }

        throw new HardwareException($"EC {state.Table.Name}轉速表寫入 {EcFanTable.Format(duties)} 後讀回 {EcFanTable.Format(readBack)}");
    }

    private void CheckSignature(TableState state)
    {
        var table = state.Table;
        byte[] values = [];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                values = _ec!.Read(table.SignatureRegisters);
                if (table.MatchesSignature(values))
                {
                    state.SignatureOk = true;
                    return;
                }
            }
            catch (HardwareException ex)
            {
                _log.Debug($"[{Name}] 讀取{table.Name}簽章失敗：{ex.Message}");
            }

            if (_ecFactory is null)
            {
                Thread.Sleep(300);
            }
        }

        state.SignatureOk = false;
        state.SignatureProblem = values.Length == 0
            ? $"讀不到 EC 的{table.Name}門檻溫度，為了安全不寫入。"
            : $"EC 的{table.Name}門檻溫度 [{string.Join(",", values)}] 和已知的 BIOS 1.08 配置 [{string.Join(",", table.Signature)}] 不同"
              + "（BIOS 改版，或 BIOS 的 FAN Mode 改過），為了安全不寫入，只顯示讀數。";
        _log.Warn($"[{Name}] {state.SignatureProblem}");
    }

    // ───────────────────────────── 與 X1Pro-FanControl 協調 ─────────────────────────────

    private void SetPeerRunning(bool running)
    {
        if (running == _peerRunning)
        {
            return;
        }

        _peerRunning = running;
        if (running)
        {
            // 轉速表交給它：不寫回預設，只停止管理
            _aux.Desired = null;
            _main.Desired = null;
            ReleasePeerLock();
            _log.Info($"[{Name}] X1Pro-FanControl 正在執行：FanCenter 停止寫入 EC 轉速表，只監看");
        }
        else
        {
            _log.Info($"[{Name}] X1Pro-FanControl 已結束：FanCenter 可以控制 EC 風扇");
        }

        _registry?.MarkChanged();
        _status = BuildStatus();
    }

    private void AcquirePeerLock()
    {
        if (!_peer.TryAcquire(this))
        {
            SetPeerRunning(true);
            throw new HardwareException("X1Pro-FanControl 正在控制風扇");
        }
    }

    private void ReleasePeerLock() => _peer.Release(this);

    // ───────────────────────────── 其他 ─────────────────────────────

    public IEnumerable<ProviderAlert> Alerts
    {
        get
        {
            if (_device is null)
            {
                yield break;
            }

            if (_lastUpdate - _lastOverride < OverrideAlertSeconds)
            {
                yield return new ProviderAlert(
                    new EngineAlert("minisforum-ec-override", AlertSeverity.Warning, "其他程式改動了 EC 風扇轉速表",
                        $"{_lastOverrideText}，FanCenter 已重新套用。請不要同時用 X1Pro-FanControl 的 aux-fan.ps1、UXTU 或其他工具調整風扇。", _device.Id),
                    StickySeconds: 10);
            }

            if (_peerRunning)
            {
                yield return new ProviderAlert(
                    new EngineAlert("minisforum-ec-peer", AlertSeverity.Info, "X1Pro-FanControl 正在控制風扇",
                        "兩個程式同時寫 EC 會互相覆蓋，所以 FanCenter 只監看主風扇與副風扇。要改由 FanCenter 控制，請先結束 X1Pro-FanControl（系統匣「結束溫控」）。", _device.Id),
                    StickySeconds: 10);
            }

            foreach (var state in new[] { _main, _aux })
            {
                if (!state.SignatureOk && state.SignatureProblem is not null)
                {
                    yield return new ProviderAlert(
                        new EngineAlert($"minisforum-ec-signature:{state.Table.Key}", AlertSeverity.Warning, $"{state.Table.Name}：EC 配置不符，停用控制", state.SignatureProblem, _device.Id),
                        StickySeconds: 10);
                }
            }
        }
    }

    private string BuildStatus()
    {
        var parts = new List<string> { $"主機板 {X1ProEc.Board}" };
        if (!_allowControl)
        {
            parts.Add("僅監控（已在設定關閉 EC 風扇控制）");
        }
        else if (_peerRunning)
        {
            parts.Add("X1Pro-FanControl 執行中，僅監控");
        }
        else
        {
            var controllable = new[] { _main, _aux }.Where(s => s.SignatureOk).Select(s => s.Table.Name).ToList();
            parts.Add(controllable.Count == 0 ? "簽章不符，僅監控" : $"{string.Join("、", controllable)}可控制");
        }

        parts.Add("讀不到風扇轉速（只有轉速表）");
        return string.Join(" · ", parts);
    }

    internal static (string Board, string Bios) ReadBoard()
    {
        string board = string.Empty, bios = string.Empty;
        try
        {
            using (var searcher = new ManagementObjectSearcher("SELECT Product FROM Win32_BaseBoard"))
            {
                foreach (var item in searcher.Get())
                {
                    using var mo = (ManagementObject)item;
                    board = mo["Product"]?.ToString()?.Trim() ?? string.Empty;
                }
            }

            using (var searcher = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS"))
            {
                foreach (var item in searcher.Get())
                {
                    using var mo = (ManagementObject)item;
                    bios = mo["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? string.Empty;
                }
            }
        }
        catch (ManagementException)
        {
        }

        return (board, bios);
    }

    public void Dispose()
    {
        try
        {
            // 正常情況引擎已經交還；這裡是最後的保險（例如命令列工具中途結束）
            foreach (var state in new[] { _main, _aux })
            {
                if (state.Desired is not null)
                {
                    Release(state);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error($"[{Name}] 關閉時寫回 BIOS 預設轉速表失敗", ex);
        }

        if (_ec is AcpiEmbeddedController acpi && (acpi.Retries > 0 || acpi.StaleBytesDrained > 0))
        {
            _log.Info($"[{Name}] 本次執行 EC 交易逾時重來 {acpi.Retries} 次、丟棄殘留回應 {acpi.StaleBytesDrained} 個（與作業系統的 EC 存取交錯，已自動處理）");
        }

        ReleasePeerLock();
        _ec?.Dispose();
        _ec = null;
    }

    private sealed class TableState
    {
        public TableState(EcFanTable table)
        {
            Table = table;
        }

        public EcFanTable Table { get; }

        public bool SignatureOk { get; set; }

        public string? SignatureProblem { get; set; }

        /// <summary>FanCenter 要求的轉速表；null＝沒有覆寫。</summary>
        public byte[]? Desired { get; set; }

        /// <summary>最近一次從 EC 讀到的轉速表。</summary>
        public byte[]? Current { get; set; }

        public DateTime CurrentUtc { get; set; } = DateTime.MinValue;

        public DateTime LastWriteUtc { get; set; } = DateTime.MinValue;

        public IFanChannel? Channel { get; set; }
    }

    /// <summary>主風扇（CPU）：指令是保底值，EC 依 CPU 溫度在保底與 BIOS 預設之間取高者。</summary>
    private sealed class MainFanChannel : IFanChannel
    {
        private readonly MinisforumEcProvider _owner;

        public MainFanChannel(MinisforumEcProvider owner, Device device, Sensor duty)
        {
            _owner = owner;
            Device = device;
            DutySensor = duty;
        }

        public string Id => $"{Device.Id}/fan/cpu";

        public string Name => "主風扇（CPU）";

        public Device Device { get; }

        public bool CanControl => _owner.CanWrite(_owner._main);

        public double MinPercent => 0;

        public double MaxPercent => X1ProEc.Maximum;

        public bool AllowsZero => true;

        public Sensor? RpmSensor => null;

        public Sensor? DutySensor { get; }

        public bool IsSoftwareControlled => _owner._main.Desired is not null;

        public double? LastCommandedPercent { get; private set; }

        public string? ReadOnlyReason => _owner.ReadOnlyReason(_owner._main);

        public IReadOnlyList<SensorRole> CoolingRoles { get; } = [SensorRole.CpuTemperature];

        public double? EffectivePercent(double commanded) =>
            _owner._cpuTemp?.Value is double t ? Math.Max(commanded, X1ProEc.Main.DefaultDuties[X1ProEc.Main.Segment(t)]) : null;

        public void SetPercent(double percent)
        {
            var floor = (int)Math.Round(Math.Clamp(percent, 0, X1ProEc.Maximum));
            _owner.Apply(_owner._main, X1ProEc.MainFloor(floor));
            LastCommandedPercent = floor;
        }

        public void Release()
        {
            _owner.Release(_owner._main);
            LastCommandedPercent = null;
        }
    }

    /// <summary>副風扇（記憶體與 SSD）：四段寫成同一個值。</summary>
    private sealed class AuxFanChannel : IFanChannel
    {
        private readonly MinisforumEcProvider _owner;

        public AuxFanChannel(MinisforumEcProvider owner, Device device, Sensor duty)
        {
            _owner = owner;
            Device = device;
            DutySensor = duty;
        }

        public string Id => $"{Device.Id}/fan/aux";

        public string Name => "副風扇（記憶體／SSD）";

        public Device Device { get; }

        public bool CanControl => _owner.CanWrite(_owner._aux);

        public double MinPercent => X1ProEc.AuxMinimum;

        public double MaxPercent => X1ProEc.Maximum;

        public bool AllowsZero => false;

        public Sensor? RpmSensor => null;

        public Sensor? DutySensor { get; }

        public bool IsSoftwareControlled => _owner._aux.Desired is not null;

        public double? LastCommandedPercent { get; private set; }

        public string? ReadOnlyReason => _owner.ReadOnlyReason(_owner._aux);

        public IReadOnlyList<SensorRole> CoolingRoles { get; } = [SensorRole.MemoryModuleTemperature, SensorRole.StorageTemperature];

        /// <summary>讀不到記憶體／SSD 溫度時用 60%（與 X1Pro-FanControl 的 failsafeDuty 相同），不交還 BIOS 預設表。</summary>
        public double? FailsafePercent => 60;

        public void SetPercent(double percent)
        {
            var duty = (int)Math.Round(Math.Clamp(percent, X1ProEc.AuxMinimum, X1ProEc.Maximum));
            _owner.Apply(_owner._aux, X1ProEc.AuxUniform(duty));
            LastCommandedPercent = duty;
        }

        public void Release()
        {
            _owner.Release(_owner._aux);
            LastCommandedPercent = null;
        }
    }
}

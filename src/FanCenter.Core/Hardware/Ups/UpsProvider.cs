using System.ComponentModel;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Ups;

/// <summary>
/// USB 連接的 UPS（不斷電系統）：輸入／輸出／電池電壓、負載、輸出功率、電量與可撐時間。只讀取，不控制。
/// USB 讀取放在自己的背景執行緒：UPS 沒有回應時，一次查詢可能卡住好幾秒，不能讓它拖住風扇控制的週期。
/// <see cref="Update"/> 只發佈背景執行緒最近讀到的值。
/// </summary>
public sealed class UpsProvider : IHardwareProvider, IProviderAlerts, IPowerEventSource
{
    /// <summary>離 UPS 改用電池的電壓門檻不到這麼多伏特，就算「接近界限」。</summary>
    public const double NearLimitVolts = 5;

    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>超過這麼久沒有新讀數就顯示為無資料，不留著舊的電壓與負載。</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(8);

    /// <summary>電壓異常要持續這麼久才警示；更短的只留下紀錄。</summary>
    internal static readonly TimeSpan VoltageAlertHold = TimeSpan.FromSeconds(10);

    /// <summary>恢復供電後，提示顯示這麼久。</summary>
    internal static readonly TimeSpan RestoredShown = TimeSpan.FromMinutes(1);

    private readonly ILogSink _log;
    private readonly PowerEventLog _events;
    private DateTime _now;
    private readonly Func<IUpsDevice?> _open;
    private readonly bool _background;
    private readonly ManualResetEventSlim _stop = new();
    private readonly List<(Sensor Sensor, Func<UpsReading, double?> Read)> _sensors = new();
    private string? _path;
    private IUpsDevice? _ups;
    private Device? _device;
    private Thread? _thread;
    private bool _failing;
    private volatile Sample? _latest;
    private volatile bool _paused;
    private volatile string _status = "尚未啟動";

    /// <param name="eventsPath">供電異常紀錄的存檔位置；null 表示不讀也不寫。</param>
    public UpsProvider(ILogSink log, string? eventsPath = null)
    {
        _log = log;
        _events = new PowerEventLog(log, eventsPath);
        _open = OpenHid;
        _background = true;
    }

    /// <summary>測試用：注入 UPS，不啟動背景執行緒（由測試呼叫 <see cref="Poll"/>）。</summary>
    internal UpsProvider(ILogSink log, Func<IUpsDevice?> open, string? eventsPath = null)
    {
        _log = log;
        _events = new PowerEventLog(log, eventsPath);
        _open = open;
    }

    public string Name => "UPS (USB HID)";

    public string Status => _status;

    public bool IsActive => _device is not null;

    public IReadOnlyList<PowerEvent> PowerEvents => _device is null ? Array.Empty<PowerEvent>() : _events.Events;

    public void Open(HardwareRegistry registry)
    {
        UpsReading first;
        try
        {
            _ups = _open();
            if (_ups is null)
            {
                _status = "沒有偵測到 USB 連接的 UPS";
                return;
            }

            first = _ups.Read();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            _status = $"讀取 UPS 失敗：{ex.Message}";
            CloseDevice();
            return;
        }

        if (first.IsEmpty)
        {
            _status = $"{_ups.Name} 沒有提供電壓或負載，不讀取";
            CloseDevice();
            return;
        }

        var name = _ups.Name;
        var device = registry.GetOrAdd($"ups:{DeviceKeys.Slug(name)}#0", name, DeviceKind.Ups);
        device.Detail = first.RatedPower is double rated ? $"USB · 額定 {rated:0} W" : "USB";
        void Add(string key, string label, SensorKind kind, SensorRole role, Func<UpsReading, double?> read, string? unit = null)
        {
            // 這台 UPS 沒有提供的項目不建立感測器
            if (read(first) is null)
            {
                return;
            }

            var sensor = new Sensor($"{device.Id}/{key}", label, kind, device, Name) { Role = role, RolePriority = 1, CustomUnit = unit };
            device.Sensors.Add(sensor);
            _sensors.Add((sensor, read));
        }

        Add("load", "負載", SensorKind.Load, SensorRole.UpsLoad, r => r.LoadPercent);
        Add("power", "輸出功率", SensorKind.Power, SensorRole.UpsPower, r => r.ActivePower);
        Add("input-voltage", "輸入電壓（市電）", SensorKind.Voltage, SensorRole.UpsInputVoltage, r => r.InputVoltage);
        Add("output-voltage", "輸出電壓", SensorKind.Voltage, SensorRole.UpsOutputVoltage, r => r.OutputVoltage);
        Add("battery-voltage", "電池電壓", SensorKind.Voltage, SensorRole.UpsBatteryVoltage, r => r.BatteryVoltage);
        Add("charge", "電池電量", SensorKind.Level, SensorRole.UpsCharge, r => r.ChargePercent);
        Add("runtime", "預估可撐時間", SensorKind.Other, SensorRole.UpsRuntime, r => r.RuntimeSeconds / 60, "分鐘");
        Add("ac-present", "供電來源（1＝市電，0＝電池）", SensorKind.Other, SensorRole.UpsAcPresent, r => r.AcPresent is bool ac ? (ac ? 1 : 0) : null);
        Add("low-transfer", "改用電池的電壓下限", SensorKind.Other, SensorRole.UpsLowTransfer, r => r.LowTransfer, "V");
        Add("high-transfer", "改用電池的電壓上限", SensorKind.Other, SensorRole.UpsHighTransfer, r => r.HighTransfer, "V");
        Add("overload", "過載（1＝過載）", SensorKind.Other, SensorRole.UpsOverload, r => r.Overload is bool o ? (o ? 1 : 0) : null);
        Add("avr", "電壓調節（0＝未動作，1＝降壓，2＝升壓）", SensorKind.Other, SensorRole.UpsAvr,
            r => r.Buck is null && r.Boost is null ? null : r.Buck == true ? 1 : r.Boost == true ? 2 : 0);
        registry.MarkChanged();
        _device = device;

        var now = DateTime.UtcNow;
        _latest = new Sample(first, now);
        _events.Add(first, now);
        _status = $"{name}，唯讀";
        Update(now);
        if (_background)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "FanCenter UPS" };
            _thread.Start();
        }
    }

    public void Update(DateTime nowUtc)
    {
        if (_device is null)
        {
            return;
        }

        _now = nowUtc;
        _paused = !_device.PollingEnabled;
        if (_paused)
        {
            return;
        }

        var reading = _latest is { } latest && nowUtc - latest.TimeUtc <= MaxAge ? latest.Reading : null;
        foreach (var (sensor, read) in _sensors)
        {
            sensor.SetValue(reading is null ? null : read(reading), nowUtc);
        }
    }

    public IEnumerable<ProviderAlert> Alerts
    {
        get
        {
            // 讀不到 UPS 時不知道現在的狀況，不發警示（紀錄還在）
            if (_device is null || _paused || _latest is not { } latest || _now - latest.TimeUtc > MaxAge)
            {
                yield break;
            }

            foreach (var e in _events.Events)
            {
                if (Alert(e, latest.Reading) is { } alert)
                {
                    yield return new ProviderAlert(alert, StickySeconds: 1);
                }
            }
        }
    }

    private EngineAlert? Alert(PowerEvent e, UpsReading r)
    {
        var id = _device!.Id;
        var volts = e.Extreme is { } x ? $"（{x}）" : string.Empty;
        if (e.EndUtc is DateTime end)
        {
            return e.Kind == PowerEventKind.Outage && !e.Interrupted && _now - end < RestoredShown
                ? new EngineAlert("ups-restored", AlertSeverity.Info, "市電已恢復", $"{e.Title}{e.DurationText}{volts}。", id, Notify: true)
                : null;
        }

        return e.Kind switch
        {
            PowerEventKind.Outage => new EngineAlert(
                "ups-outage", AlertSeverity.Critical,
                e.MinVolts >= PowerEvent.DeadVolts ? "市電超出範圍，UPS 正在用電池" : "停電，UPS 正在用電池",
                $"{(r.RuntimeSeconds is double s ? $"以目前負載約可再撐 {s / 60:0} 分鐘。" : string.Empty)}請儲存工作，時間不夠時先關機。", id, Notify: true),
            PowerEventKind.Overload => new EngineAlert(
                "ups-overload", AlertSeverity.Critical, "UPS 過載",
                $"負載 {r.LoadPercent:0}%，UPS 可能直接斷電。請減少負載，或把部分設備改插到其他插座。", id, Notify: true),
            _ when e.Duration >= VoltageAlertHold => new EngineAlert(
                "ups-voltage", AlertSeverity.Warning, $"市電{e.Title}",
                $"目前 {r.InputVoltage:0} V{(r is { LowTransfer: double lo, HighTransfer: double hi } ? $"；低於 {lo:0} V 或高於 {hi:0} V 時 UPS 會改用電池" : string.Empty)}。", id, Notify: true),
            _ => null,
        };
    }

    private void Run()
    {
        while (!_stop.Wait(PollInterval))
        {
            if (_paused)
            {
                continue;
            }

            try
            {
                Poll(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                // 背景執行緒的例外會結束整個程式（連風扇控制一起），所以全部攔下
                Fail(ex.Message);
            }
        }

        CloseDevice();
    }

    /// <summary>讀一次；失敗（例如拔掉 USB、電腦剛睡醒）就關閉，下一次重新開啟。</summary>
    internal void Poll(DateTime nowUtc)
    {
        try
        {
            _ups ??= _open();
            if (_ups is null)
            {
                Fail("USB 已中斷");
                return;
            }

            var reading = _ups.Read();
            _latest = new Sample(reading, nowUtc);
            _events.Add(reading, nowUtc);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            Fail(ex.Message);
            return;
        }

        if (_failing)
        {
            _failing = false;
            _status = $"{_ups.Name}，唯讀";
            _log.Info($"[{Name}] 恢復讀取");
        }
    }

    private void Fail(string reason)
    {
        CloseDevice();
        if (!_failing)
        {
            _failing = true;
            _status = $"讀不到 UPS：{reason}，持續重試";
            _log.Warn($"[{Name}] {_status}");
        }
    }

    private IUpsDevice? OpenHid()
    {
        if (_path is not null)
        {
            return HidUps.TryOpen(_path);
        }

        foreach (var path in HidUps.InterfacePaths())
        {
            if (HidUps.TryOpen(path) is { } ups)
            {
                _path = path;
                return ups;
            }
        }

        return null;
    }

    private void CloseDevice()
    {
        _ups?.Dispose();
        _ups = null;
    }

    public void Dispose()
    {
        _stop.Set();
        if (_thread is null)
        {
            CloseDevice();
        }
        else
        {
            // 裝置由背景執行緒自己關閉；卡在 USB 查詢時不等它，免得拖住程式結束
            _thread.Join(TimeSpan.FromMilliseconds(500));
        }
    }

    private sealed record Sample(UpsReading Reading, DateTime TimeUtc);
}

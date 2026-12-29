using System.Text.RegularExpressions;
using FanCenter.Core.Config;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware;

/// <summary>
/// 外接顯示卡的電源供應器。這種電源沒有資料線接到電腦，所以由它供電的那張顯示卡來推算：
/// 各路供電輸入（PCIe 插槽、8-pin）的功耗與電流加總就是電源的 12 V 輸出，電壓取各路最低的一個。
/// 都是在顯示卡端量到的，不含電源本身的轉換損耗，也不含顯示卡埠自己的少量耗電；電壓已包含線材的壓降。
/// 電源也插在 UPS 上時，另外估算 UPS 上其他設備（主機、螢幕等）的用電。
/// 只讀登錄表裡的感測器，不碰硬體；必須排在建立這些感測器的 NVML 與 UPS provider 後面。
/// 哪張卡是外接的無法可靠判斷，所以要使用者在設定開啟。
/// </summary>
public sealed partial class ExternalPsuProvider : IHardwareProvider, IProviderAlerts
{
    /// <summary>ATX 規格 12 V 容許 ±5%，低於 11.4 V 就超出規格。</summary>
    public const double CriticalVolts = 11.4;

    public const double WarnVolts = 11.6;

    /// <summary>電流太小時由功耗推算的電壓不準，這種電流的供電輸入不列入最低電壓，也不用來警示。</summary>
    internal const double MinAmps = 1;

    /// <summary>閒置時（每一路都低於 <see cref="MinAmps"/>）改顯示電流最大那一路的電壓，但至少要有這麼多電流。</summary>
    internal const double IdleMinAmps = 0.3;

    /// <summary>電壓要持續偏低這麼久才警示，負載突然變動時的瞬間壓降不算。</summary>
    internal static readonly TimeSpan LowHold = TimeSpan.FromSeconds(10);

    /// <summary>估算插座端用電時假設的電源轉換效率（實際隨負載約 85–92%）。</summary>
    internal const double AssumedEfficiency = 0.9;

    /// <summary>
    /// 估算其他設備用電的平均時間。UPS 約 2 秒才更新一次，顯示卡負載又常在一兩秒內變動上百瓦，
    /// 直接相減會跳動得很厲害，所以兩邊各自平均後再相減。
    /// </summary>
    internal static readonly TimeSpan AverageWindow = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan FreshAge = TimeSpan.FromSeconds(5);

    private readonly ILogSink _log;
    private readonly bool _enabled;
    private readonly double? _ratedWatts;
    private readonly bool _onUps;
    private readonly List<Rail> _rails = new();
    private Device? _device;
    private Sensor _power = null!, _current = null!, _voltage = null!;
    private Sensor? _load;
    private Sensor? _upsPower;
    private Sensor? _other;
    private readonly Queue<(DateTime Time, double Ups, double Psu)> _history = new();
    private DateTime? _lowSince;
    private DateTime? _criticalSince;
    private DateTime _now;
    private string _status = "尚未啟動";

    public ExternalPsuProvider(ILogSink log, AppConfig config)
    {
        _log = log;
        _enabled = config.ExternalPsuEnabled;
        _ratedWatts = config.ExternalPsuRatedWatts is > 0 and var rated ? rated : null;
        _onUps = config.ExternalPsuOnUps;
    }

    public string Name => "外接電源（由顯示卡推算）";

    public string Status => _status;

    public bool IsActive => _device is not null;

    public void Open(HardwareRegistry registry)
    {
        if (!_enabled)
        {
            _status = "未開啟（設定 › 進階）";
            return;
        }

        var gpu = registry.OfKind(DeviceKind.Gpu).FirstOrDefault(g => FindRails(g).Count > 0);
        if (gpu is null)
        {
            _status = "沒有顯示卡提供各供電輸入的電流，無法推算";
            return;
        }

        _rails.AddRange(FindRails(gpu));
        var device = registry.GetOrAdd("psu:external-gpu", "外接電源", DeviceKind.Psu);
        device.Detail = string.Join(" · ", new[]
        {
            gpu.Name.Replace("NVIDIA GeForce ", string.Empty, StringComparison.OrdinalIgnoreCase),
            _ratedWatts is double w ? $"額定 {w:0} W" : null,
            _onUps ? "接 UPS" : null,
        }.Where(s => s is not null));
        _power = Add(device, "power", "12V 輸出功率", SensorKind.Power, SensorRole.PsuPower);
        _load = _ratedWatts is null ? null : Add(device, "load", "負載（占額定）", SensorKind.Load, SensorRole.PsuLoad);
        _voltage = Add(device, "voltage", "12V 電壓（各路最低）", SensorKind.Voltage, SensorRole.PsuVoltage);
        _current = Add(device, "current", "12V 電流合計", SensorKind.Current, SensorRole.PsuCurrent);
        if (_onUps && registry.FirstOfKind(DeviceKind.Ups) is { } ups && ups.FindByRole(SensorRole.UpsPower) is { } upsPower)
        {
            _upsPower = upsPower;
            _other = Add(ups, "other-power", "主機與其他設備用電（估算）", SensorKind.Power, SensorRole.UpsOtherPower);
        }

        registry.MarkChanged();
        _device = device;
        _status = $"由 {gpu.Name} 的 {_rails.Count} 路供電輸入推算";
        _log.Debug($"[{Name}] {_status}");
    }

    public void Update(DateTime nowUtc)
    {
        if (_device is null || !_device.PollingEnabled)
        {
            _lowSince = _criticalSince = null;
            _history.Clear();
            _other?.SetValue(null, nowUtc);
            return;
        }

        _now = nowUtc;

        // 少一路就不加總，免得顯示偏低的總輸出（例如顯示卡休眠時全部沒有新資料）
        var complete = _rails.All(r => r.Power.IsFresh(nowUtc, FreshAge) && r.Current.IsFresh(nowUtc, FreshAge));
        double? watts = complete ? _rails.Sum(r => r.Power.Value!.Value) : null;
        _power.SetValue(watts, nowUtc);
        _current.SetValue(complete ? _rails.Sum(r => r.Current.Value!.Value) : null, nowUtc);
        _load?.SetValue(100 * watts / _ratedWatts, nowUtc);
        UpdateOther(watts, nowUtc);

        var volts = complete
            ? _rails.Where(r => r.Current.Value >= MinAmps && r.Voltage.IsFresh(nowUtc, FreshAge)).Min(r => r.Voltage.Value)
            : null;
        var idle = complete && volts is null ? _rails.MaxBy(r => r.Current.Value) : null;
        _voltage.SetValue(volts ?? (idle?.Current.Value >= IdleMinAmps && idle.Voltage.IsFresh(nowUtc, FreshAge) ? idle.Voltage.Value : null), nowUtc);
        _lowSince = volts < WarnVolts ? _lowSince ?? nowUtc : null;
        _criticalSince = volts < CriticalVolts ? _criticalSince ?? nowUtc : null;
    }

    private void UpdateOther(double? psuWatts, DateTime nowUtc)
    {
        if (_other is null)
        {
            return;
        }

        if (psuWatts is not double psu || !_upsPower!.IsFresh(nowUtc, FreshAge))
        {
            _history.Clear();
            _other.SetValue(null, nowUtc);
            return;
        }

        _history.Enqueue((nowUtc, _upsPower.Value!.Value, psu));
        while (nowUtc - _history.Peek().Time > AverageWindow)
        {
            _history.Dequeue();
        }

        // 資料還不到半個平均時間時不顯示，避免啟動時的誤差
        _other.SetValue(
            nowUtc - _history.Peek().Time >= AverageWindow / 2
                ? Math.Max(0, _history.Average(h => h.Ups) - (_history.Average(h => h.Psu) / AssumedEfficiency))
                : null,
            nowUtc);
    }

    public IEnumerable<ProviderAlert> Alerts
    {
        get
        {
            var critical = _criticalSince is { } c && _now - c >= LowHold;
            if (_device is null || (!critical && !(_lowSince is { } low && _now - low >= LowHold)))
            {
                yield break;
            }

            yield return new ProviderAlert(new EngineAlert(
                "external-psu-voltage",
                critical ? AlertSeverity.Critical : AlertSeverity.Warning,
                critical ? "外接電源 12V 低於規格" : "外接電源 12V 偏低",
                $"顯示卡端量到 {_voltage.Value:0.00} V（ATX 規格是 11.4–12.6 V）。可能是電源負載過重、老化，或電源線接觸不良。",
                _device.Id,
                Notify: critical));
        }
    }

    public void Dispose()
    {
    }

    private Sensor Add(Device device, string key, string name, SensorKind kind, SensorRole role)
    {
        var sensor = new Sensor($"{device.Id}/{key}", name, kind, device, Name) { Role = role, RolePriority = 1 };
        device.Sensors.Add(sensor);
        return sensor;
    }

    /// <summary>顯示卡的各路供電輸入；任何一路沒有電流或電壓感測器時傳回空的（加總會不完整）。</summary>
    private static List<Rail> FindRails(Device gpu)
    {
        var rails = new List<Rail>();
        foreach (var power in gpu.Sensors.Where(s => RailPowerId().IsMatch(s.Id)))
        {
            var prefix = power.Id[..^"power".Length];
            var current = gpu.Sensors.FirstOrDefault(s => s.Id == prefix + "current");
            var voltage = gpu.Sensors.FirstOrDefault(s => s.Id == prefix + "voltage");
            if (current is null || voltage is null)
            {
                return new List<Rail>();
            }

            rails.Add(new Rail(power, current, voltage));
        }

        return rails;
    }

    [GeneratedRegex(@"/nvapi/input-\d+/power$")]
    private static partial Regex RailPowerId();

    private sealed record Rail(Sensor Power, Sensor Current, Sensor Voltage);
}

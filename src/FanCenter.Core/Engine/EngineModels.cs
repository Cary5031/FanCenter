using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Model;

namespace FanCenter.Core.Engine;

public enum AlertSeverity
{
    Info,
    Warning,
    Critical,
}

/// <param name="Notify">介面縮在系統匣時也跳出通知（只用在可能造成損壞、需要使用者處理的狀況）。</param>
public sealed record EngineAlert(string Key, AlertSeverity Severity, string Title, string Message, string? DeviceId, bool Notify = false);

public sealed record SensorSample(double? Value, double? Min, double? Max);

public sealed record FanState(
    string FanId,
    FanControlMode Mode,
    bool Controlled,
    double? CommandedPercent,
    double? DutyPercent,
    double? Rpm,
    bool Emergency,
    string Status,
    string? Error,
    SmartOutput? Smart,
    double? DemandPercent,
    double? CurveInput,
    bool Following = false);

/// <summary>共用散熱模組（例如筆電 CPU／GPU 風扇）的雙風扇同步狀態。</summary>
/// <param name="GroupId">散熱模組所在裝置的 Id。</param>
/// <param name="Ready">同組至少兩個風扇在軟體控制下（非自動模式），同步才有作用。</param>
public sealed record FanSyncState(
    string GroupId,
    IReadOnlyList<string> FanIds,
    bool Enabled,
    bool Ready,
    bool Active,
    double? CpuTemperature,
    string? CpuLabel,
    double? GpuTemperature,
    string? GpuLabel,
    string Status);

public sealed record PowerLimitState(
    string ChannelId,
    PowerLimitMode Mode,
    double? LimitWatts,
    double? DrawWatts,
    bool Owned,
    bool Throttling,
    string? GoverningName,
    string Status,
    string? Error);

public sealed record PowerModeState(string ChannelId, string? CurrentKey, string? DesiredKey, bool Managed, string? Error);

/// <summary>每個控制週期發佈一次的不可變快照，UI 只讀這個（不直接碰硬體物件）。</summary>
public sealed record EngineSnapshot(
    DateTime TimeUtc,
    double TickMilliseconds,
    long Sequence,
    int LayoutVersion,
    IReadOnlyDictionary<string, SensorSample> Sensors,
    IReadOnlyList<FanState> Fans,
    IReadOnlyList<PowerLimitState> PowerLimits,
    IReadOnlyList<PowerModeState> PowerModes,
    IReadOnlyList<EngineAlert> Alerts,
    string? SimulationPhase,
    IReadOnlyList<FanSyncState> FanSyncs,
    IReadOnlyList<PowerEvent>? PowerEvents = null)
{
    public double? Value(string? sensorId) =>
        sensorId is not null && Sensors.TryGetValue(sensorId, out var s) ? s.Value : null;
}

public sealed record SensorInfo(string Id, string Name, SensorKind Kind, SensorRole Role, int RolePriority, string Unit, string Source, string DeviceId);

public sealed record FanInfo(string Id, string Name, string DeviceId, bool CanControl, double MinPercent, double MaxPercent, bool AllowsZero, string? RpmSensorId, string? DutySensorId, string? ReadOnlyReason = null, IReadOnlyList<SensorRole>? CoolingRoles = null, double? FailsafePercent = null);

public sealed record PowerLimitInfo(string Id, string Name, string DeviceId, bool CanControl, double MinWatts, double MaxWatts, double DefaultWatts, double? StartupWatts, string? PowerSensorId, string? Description = null, string? ReadOnlyReason = null);

public sealed record PowerModeInfo(string Id, string Name, string DeviceId, bool CanControl, IReadOnlyList<PowerModeOption> Options, string? Description, string? StartupKey, string? ReadOnlyReason = null);

public sealed record DeviceInfo(
    string Id,
    string Name,
    DeviceKind Kind,
    string? Detail,
    IReadOnlyList<SensorInfo> Sensors,
    IReadOnlyList<FanInfo> Fans,
    IReadOnlyList<PowerLimitInfo> PowerLimits,
    IReadOnlyList<PowerModeInfo> PowerModes)
{
    public SensorInfo? Role(SensorRole role) =>
        Sensors.Where(s => s.Role == role).OrderBy(s => s.RolePriority).FirstOrDefault();
}

public sealed record ProviderInfo(string Name, string Status, bool Active);

/// <summary>硬體結構的不可變描述（UI 用）。</summary>
public sealed record HardwareLayout(int Version, IReadOnlyList<DeviceInfo> Devices, IReadOnlyList<ProviderInfo> Providers)
{
    public IEnumerable<SensorInfo> Sensors => Devices.SelectMany(d => d.Sensors);

    public IEnumerable<FanInfo> Fans => Devices.SelectMany(d => d.Fans);

    public SensorInfo? FindSensor(string? id) => id is null ? null : Sensors.FirstOrDefault(s => s.Id == id);

    public DeviceInfo? FindDevice(string? id) => id is null ? null : Devices.FirstOrDefault(d => d.Id == id);

    public static HardwareLayout From(HardwareHub hub) => new(
        hub.Registry.Version,
        hub.Registry.Devices.Select(d => new DeviceInfo(
            d.Id,
            d.Name,
            d.Kind,
            d.Detail,
            d.Sensors.Select(s => new SensorInfo(s.Id, s.Name, s.Kind, s.Role, s.RolePriority, s.Unit, s.Source, d.Id)).ToList(),
            d.Fans.Select(f => new FanInfo(f.Id, f.Name, d.Id, f.CanControl, f.MinPercent, f.MaxPercent, f.AllowsZero, f.RpmSensor?.Id, f.DutySensor?.Id, f.CanControl ? null : f.ReadOnlyReason, f.CoolingRoles, f.FailsafePercent)).ToList(),
            d.PowerLimits.Select(p => new PowerLimitInfo(p.Id, p.Name, d.Id, p.CanControl, p.MinWatts, p.MaxWatts, p.DefaultWatts, p.StartupLimitWatts, p.PowerSensor?.Id, p.Description, p.CanControl ? null : p.ReadOnlyReason)).ToList(),
            d.PowerModes.Select(m => new PowerModeInfo(m.Id, m.Name, d.Id, m.CanControl, m.Options, m.Description, m.StartupKey, m.CanControl ? null : m.ReadOnlyReason)).ToList())).ToList(),
        hub.Providers.Select(p => new ProviderInfo(p.Name, p.Status, p.IsActive)).ToList());
}

/// <summary>警示去彈跳：條件需持續一段時間才發出，條件消失一段時間後才清除。</summary>
internal sealed class AlertTracker
{
    private readonly Dictionary<string, Entry> _entries = new();
    private double _time;

    public void Advance(double dt) => _time += dt;

    public void Raise(EngineAlert alert, double holdSeconds = 0, double stickySeconds = 5)
    {
        if (_entries.TryGetValue(alert.Key, out var entry))
        {
            entry.LastTrue = _time;
            entry.Alert = alert;
            entry.Sticky = stickySeconds;
        }
        else
        {
            _entries[alert.Key] = new Entry { Since = _time, LastTrue = _time, Hold = holdSeconds, Sticky = stickySeconds, Alert = alert };
        }
    }

    public IReadOnlyList<EngineAlert> Active()
    {
        foreach (var key in _entries.Where(e => _time - e.Value.LastTrue > e.Value.Sticky).Select(e => e.Key).ToList())
        {
            _entries.Remove(key);
        }

        return _entries.Values
            .Where(e => _time - e.Since >= e.Hold)
            .Select(e => e.Alert)
            .OrderByDescending(a => a.Severity)
            .ToList();
    }

    private sealed class Entry
    {
        public double Since { get; set; }

        public double LastTrue { get; set; }

        public double Hold { get; set; }

        public double Sticky { get; set; }

        public EngineAlert Alert { get; set; } = null!;
    }
}

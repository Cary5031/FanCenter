using System.Text.Json;
using System.Text.Json.Serialization;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Model;

namespace FanCenter.Core.Engine;

/// <summary>執行中的 FanCenter 本身的資訊（由圖形介面提供）。</summary>
public sealed record StatusAppInfo(string Version, DateTime StartedUtc, bool Simulated);

/// <summary>
/// 唯讀的狀態報告：硬體結構（<see cref="HardwareLayout"/>）＋最新快照（<see cref="EngineSnapshot"/>）＋各風扇的模式。
/// 本機狀態 API（<c>GET /api/status</c>）輸出的就是它的 JSON，狀態網頁（FanCenter.Web）依此顯示。
/// 只讀取已發佈的不可變物件，不碰硬體、不經過控制執行緒。
/// </summary>
/// <param name="Schema">JSON 格式版本；欄位有不相容的改變時加一。</param>
/// <param name="TimeUtc">快照時間；控制引擎還沒完成第一個週期時是 null（感測器數值也都是 null）。</param>
public sealed record StatusReport(
    int Schema,
    StatusApp App,
    DateTime? TimeUtc,
    long Sequence,
    double? TickMilliseconds,
    IReadOnlyList<StatusDevice> Devices,
    IReadOnlyList<StatusAlert> Alerts,
    IReadOnlyList<FanSyncState> FanSyncs,
    IReadOnlyList<ProviderInfo> Providers,
    IReadOnlyList<StatusPowerEvent>? PowerEvents = null)
{
    public const int CurrentSchema = 1;

    /// <summary>報告每兩秒傳一次，只附最近的供電異常。</summary>
    internal const int MaxPowerEvents = 30;

    /// <summary>API 輸出用的 JSON 設定：camelCase、列舉輸出名稱、省略 null。</summary>
    public static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static StatusReport Build(HardwareLayout layout, EngineSnapshot? snapshot, AppConfig config, StatusAppInfo app)
    {
        var fanStates = snapshot?.Fans.ToDictionary(f => f.FanId, StringComparer.OrdinalIgnoreCase)
                        ?? new Dictionary<string, FanState>(StringComparer.OrdinalIgnoreCase);
        var limitStates = snapshot?.PowerLimits.ToDictionary(p => p.ChannelId, StringComparer.OrdinalIgnoreCase)
                          ?? new Dictionary<string, PowerLimitState>(StringComparer.OrdinalIgnoreCase);
        var modeStates = snapshot?.PowerModes.ToDictionary(m => m.ChannelId, StringComparer.OrdinalIgnoreCase)
                         ?? new Dictionary<string, PowerModeState>(StringComparer.OrdinalIgnoreCase);
        var sensorNames = layout.Sensors.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                                        .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

        var devices = layout.Devices.Select(d => new StatusDevice(
            d.Id,
            d.Name,
            d.Kind,
            d.Detail,
            d.Sensors.Select(s => Sensor(s, snapshot)).ToList(),
            d.Fans.Select(f => Fan(f, fanStates.GetValueOrDefault(f.Id), config, sensorNames)).ToList(),
            d.PowerLimits.Select(p => PowerLimit(p, limitStates.GetValueOrDefault(p.Id))).ToList(),
            d.PowerModes.Select(m => PowerMode(m, modeStates.GetValueOrDefault(m.Id))).ToList())).ToList();

        return new StatusReport(
            CurrentSchema,
            new StatusApp(app.Version, app.StartedUtc, app.Simulated, snapshot?.SimulationPhase),
            snapshot?.TimeUtc,
            snapshot?.Sequence ?? 0,
            Finite(snapshot?.TickMilliseconds),
            devices,
            snapshot?.Alerts.Select(a => new StatusAlert(a.Key, a.Severity, a.Title, a.Message, a.DeviceId, a.Notify)).ToList()
                ?? new List<StatusAlert>(),
            snapshot?.FanSyncs.Select(Sanitize).ToList() ?? new List<FanSyncState>(),
            layout.Providers,
            snapshot?.PowerEvents?.Take(MaxPowerEvents).Select(e => new StatusPowerEvent(e.Kind, e.Title, e.StartUtc, e.EndUtc, e.DurationText, e.Extreme)).ToList());
    }

    public byte[] ToUtf8Json() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    private static StatusSensor Sensor(SensorInfo s, EngineSnapshot? snapshot)
    {
        SensorSample? sample = null;
        snapshot?.Sensors.TryGetValue(s.Id, out sample);
        return new StatusSensor(s.Id, s.Name, s.Kind, s.Role, s.Unit, s.Source, Finite(sample?.Value), Finite(sample?.Min), Finite(sample?.Max));
    }

    private static StatusFan Fan(FanInfo info, FanState? state, AppConfig config, IReadOnlyDictionary<string, string> sensorNames)
    {
        config.Fans.TryGetValue(info.Id, out var fanConfig);
        var mode = state?.Mode ?? fanConfig?.Mode ?? FanControlMode.Auto;
        return new StatusFan(
            info.Id,
            info.Name,
            info.CanControl,
            info.ReadOnlyReason,
            info.CoolingRoles,
            Finite(info.FailsafePercent),
            mode,
            mode == FanControlMode.Smart ? fanConfig?.Smart.Profile ?? AcousticProfile.Balanced : null,
            state?.Controlled ?? false,
            Finite(state?.CommandedPercent),
            Finite(state?.DutyPercent),
            Finite(state?.Rpm),
            Finite(state?.DemandPercent),
            state?.Emergency ?? false,
            state?.Following ?? false,
            state?.Status,
            state?.Error,
            state?.Smart is { } smart ? Smart(smart, sensorNames) : null);
    }

    private static StatusSmart Smart(SmartOutput smart, IReadOnlyDictionary<string, string> sensorNames)
    {
        var constraints = smart.Constraints.Select(c => new StatusConstraint(
            c.SensorId,
            c.Name,
            c.Role,
            Finite(c.Temperature),
            Finite(c.Target),
            Finite(c.Critical),
            Finite(c.Predicted),
            Finite(c.SteadyState),
            Finite(c.Demand),
            Finite(c.ModelConfidence),
            c.ModelSamples,
            c.Governing,
            c.Stale,
            Finite(c.Correction))).ToList();
        string? governingName = null;
        if (smart.GoverningSensorId is { } id)
        {
            governingName = smart.Constraints.FirstOrDefault(c => string.Equals(c.SensorId, id, StringComparison.OrdinalIgnoreCase))?.Name
                            ?? sensorNames.GetValueOrDefault(id);
        }

        return new StatusSmart(
            Finite(smart.Demand),
            Finite(smart.OwnDemand),
            smart.Emergency,
            smart.AllStale,
            smart.Saturated,
            smart.GoverningSensorId,
            governingName,
            smart.Summary,
            constraints);
    }

    private static StatusPowerLimit PowerLimit(PowerLimitInfo info, PowerLimitState? state) => new(
        info.Id,
        info.Name,
        info.CanControl,
        info.ReadOnlyReason,
        info.Description,
        Finite(info.MinWatts),
        Finite(info.MaxWatts),
        Finite(info.DefaultWatts),
        state?.Mode ?? PowerLimitMode.Unmanaged,
        Finite(state?.LimitWatts),
        Finite(state?.DrawWatts),
        state?.Owned ?? false,
        state?.Throttling ?? false,
        state?.GoverningName,
        state?.Status,
        state?.Error);

    private static StatusPowerMode PowerMode(PowerModeInfo info, PowerModeState? state)
    {
        string? NameOf(string? key) => key is null ? null : info.Options.FirstOrDefault(o => o.Key == key)?.Name ?? key;
        return new StatusPowerMode(
            info.Id,
            info.Name,
            info.CanControl,
            info.ReadOnlyReason,
            state?.CurrentKey,
            NameOf(state?.CurrentKey),
            state?.DesiredKey,
            NameOf(state?.DesiredKey),
            state?.Managed ?? false,
            state?.Error);
    }

    private static FanSyncState Sanitize(FanSyncState s) => s with
    {
        CpuTemperature = Finite(s.CpuTemperature),
        GpuTemperature = Finite(s.GpuTemperature),
    };

    /// <summary>JSON 不接受 NaN／無限大：一律輸出 null；其餘四捨五入到小數 3 位，減少輸出量。</summary>
    internal static double? Finite(double? value) =>
        value is double v && double.IsFinite(v) ? Math.Round(v, 3) : null;

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

public sealed record StatusApp(string Version, DateTime StartedUtc, bool Simulated, string? SimulationPhase);

public sealed record StatusDevice(
    string Id,
    string Name,
    DeviceKind Kind,
    string? Detail,
    IReadOnlyList<StatusSensor> Sensors,
    IReadOnlyList<StatusFan> Fans,
    IReadOnlyList<StatusPowerLimit> PowerLimits,
    IReadOnlyList<StatusPowerMode> PowerModes);

public sealed record StatusSensor(
    string Id,
    string Name,
    SensorKind Kind,
    SensorRole Role,
    string Unit,
    string Source,
    double? Value,
    double? Min,
    double? Max);

/// <param name="Profile">智慧模式的聲學設定檔；其他模式是 null。</param>
/// <param name="CommandedPercent">軟體下達的轉速（%）；交還硬體時是 null。</param>
/// <param name="DutyPercent">硬體回報的工作週期（%）。</param>
/// <param name="DemandPercent">智慧控溫／曲線算出的需求（%）。</param>
public sealed record StatusFan(
    string Id,
    string Name,
    bool CanControl,
    string? ReadOnlyReason,
    IReadOnlyList<SensorRole>? CoolingRoles,
    double? FailsafePercent,
    FanControlMode Mode,
    AcousticProfile? Profile,
    bool Controlled,
    double? CommandedPercent,
    double? DutyPercent,
    double? Rpm,
    double? DemandPercent,
    bool Emergency,
    bool Following,
    string? Status,
    string? Error,
    StatusSmart? Smart);

public sealed record StatusSmart(
    double? Demand,
    double? OwnDemand,
    bool Emergency,
    bool AllStale,
    bool Saturated,
    string? GoverningSensorId,
    string? GoverningName,
    string Summary,
    IReadOnlyList<StatusConstraint> Constraints);

public sealed record StatusConstraint(
    string SensorId,
    string Name,
    SensorRole Role,
    double? Temperature,
    double? Target,
    double? Critical,
    double? Predicted,
    double? SteadyState,
    double? Demand,
    double? ModelConfidence,
    int ModelSamples,
    bool Governing,
    bool Stale,
    double? Correction = null);

public sealed record StatusPowerLimit(
    string Id,
    string Name,
    bool CanControl,
    string? ReadOnlyReason,
    string? Description,
    double? MinWatts,
    double? MaxWatts,
    double? DefaultWatts,
    PowerLimitMode Mode,
    double? LimitWatts,
    double? DrawWatts,
    bool Owned,
    bool Throttling,
    string? GoverningName,
    string? Status,
    string? Error);

public sealed record StatusPowerMode(
    string Id,
    string Name,
    bool CanControl,
    string? ReadOnlyReason,
    string? CurrentKey,
    string? CurrentName,
    string? DesiredKey,
    string? DesiredName,
    bool Managed,
    string? Error);

/// <summary>UPS 記錄到的供電異常；沒有 <paramref name="EndUtc"/> 代表還在發生。</summary>
public sealed record StatusPowerEvent(PowerEventKind Kind, string Title, DateTime StartUtc, DateTime? EndUtc, string Duration, string? Extreme);

public sealed record StatusAlert(string Key, AlertSeverity Severity, string Title, string Message, string? DeviceId, bool Notify);

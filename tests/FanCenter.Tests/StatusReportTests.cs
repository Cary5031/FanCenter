using System.Text.Json;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>本機狀態 API 輸出的報告：內容與快照一致、JSON 可解析、不輸出 NaN。</summary>
public sealed class StatusReportTests : IDisposable
{
    private static readonly StatusAppInfo App = new("9.9.9+test", new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc), Simulated: true);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fancenter-status-" + Guid.NewGuid().ToString("N"));

    public StatusReportTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ControlEngine CreateEngine(HardwareHub hub) =>
        new(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(Path.Combine(_dir, "recovery.json")), NullLog.Instance);

    [Fact]
    public void ReportIncludesPowerEvents()
    {
        using var hub = new HardwareHub(new IHardwareProvider[] { new SimulatedProvider() }, NullLog.Instance);
        var engine = CreateEngine(hub);
        engine.Initialize();
        var snapshot = engine.Step(DateTime.UtcNow.AddSeconds(1));
        using var json = JsonDocument.Parse(StatusReport.Build(engine.Layout, snapshot, engine.Config, App).ToUtf8Json());

        var first = json.RootElement.GetProperty("powerEvents")[0];
        Assert.Equal("Sag", first.GetProperty("kind").GetString());
        Assert.Equal("電壓偏低", first.GetProperty("title").GetString());
        Assert.Equal("約 6 秒", first.GetProperty("duration").GetString());
        Assert.EndsWith("Z", first.GetProperty("startUtc").GetString());
    }

    [Fact]
    public void ReportMatchesSnapshotAndLayout()
    {
        using var hub = new HardwareHub(new IHardwareProvider[] { new SimulatedProvider() }, NullLog.Instance);
        var engine = CreateEngine(hub);
        engine.Initialize();
        engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Performance, includePower: true));
        var t0 = DateTime.UtcNow;
        EngineSnapshot? snapshot = null;
        for (var t = 1; t <= 5; t++)
        {
            snapshot = engine.Step(t0.AddSeconds(t));
        }

        var report = StatusReport.Build(engine.Layout, snapshot, engine.Config, App);

        Assert.Equal(StatusReport.CurrentSchema, report.Schema);
        Assert.Equal(snapshot!.TimeUtc, report.TimeUtc);
        Assert.Equal(snapshot.Sequence, report.Sequence);
        Assert.Equal(engine.Layout.Devices.Select(d => d.Id), report.Devices.Select(d => d.Id));
        Assert.Equal(engine.Layout.Sensors.Count(), report.Devices.Sum(d => d.Sensors.Count));

        var hotSpot = report.Devices.SelectMany(d => d.Sensors).Single(s => s.Id == SimulationBench.HotSpot);
        Assert.Equal(SensorKind.Temperature, hotSpot.Kind);
        Assert.Equal("°C", hotSpot.Unit);
        Assert.Equal(Math.Round(snapshot.Value(SimulationBench.HotSpot)!.Value, 3), hotSpot.Value);

        var fan = report.Devices.SelectMany(d => d.Fans).Single(f => f.Id == SimulationBench.GpuFan);
        var fanState = snapshot.Fans.Single(f => f.FanId == SimulationBench.GpuFan);
        Assert.Equal(FanControlMode.Smart, fan.Mode);
        Assert.Equal(AcousticProfile.Performance, fan.Profile);
        Assert.Equal(fanState.Controlled, fan.Controlled);
        Assert.NotNull(fan.Smart);
        Assert.NotEmpty(fan.Smart!.Constraints);
        if (fan.Smart.GoverningSensorId is not null)
        {
            Assert.False(string.IsNullOrEmpty(fan.Smart.GoverningName));
        }

        var limit = report.Devices.SelectMany(d => d.PowerLimits).Single(p => p.Id == SimulationBench.PowerLimit);
        Assert.Equal(PowerLimitMode.Smart, limit.Mode);
        Assert.NotNull(limit.MaxWatts);
    }

    [Fact]
    public void JsonUsesCamelCaseAndEnumNames()
    {
        using var hub = new HardwareHub(new IHardwareProvider[] { new SimulatedProvider() }, NullLog.Instance);
        var engine = CreateEngine(hub);
        engine.Initialize();
        var snapshot = engine.Step(DateTime.UtcNow.AddSeconds(1));

        var json = StatusReport.Build(engine.Layout, snapshot, engine.Config, App).ToUtf8Json();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(StatusReport.CurrentSchema, root.GetProperty("schema").GetInt32());
        Assert.Equal("9.9.9+test", root.GetProperty("app").GetProperty("version").GetString());
        var gpu = root.GetProperty("devices").EnumerateArray().Single(d => d.GetProperty("id").GetString() == SimulationBench.GpuId);
        Assert.Equal("Gpu", gpu.GetProperty("kind").GetString());
        var hotSpot = gpu.GetProperty("sensors").EnumerateArray().Single(s => s.GetProperty("id").GetString() == SimulationBench.HotSpot);
        Assert.Equal("Temperature", hotSpot.GetProperty("kind").GetString());
        Assert.Equal("GpuHotSpotTemperature", hotSpot.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Number, hotSpot.GetProperty("value").ValueKind);
        var fan = gpu.GetProperty("fans").EnumerateArray().Single(f => f.GetProperty("id").GetString() == SimulationBench.GpuFan);
        Assert.Equal("Auto", fan.GetProperty("mode").GetString());
        Assert.False(fan.TryGetProperty("profile", out _), "非智慧模式不輸出聲學設定檔");
    }

    [Fact]
    public void GpuReportsMemoryUsageOncePerRole()
    {
        using var hub = new HardwareHub(new IHardwareProvider[] { new SimulatedProvider() }, NullLog.Instance);
        var engine = CreateEngine(hub);
        engine.Initialize();
        var t0 = DateTime.UtcNow;
        EngineSnapshot? snapshot = null;
        for (var t = 1; t <= 3; t++)
        {
            snapshot = engine.Step(t0.AddSeconds(t));
        }

        var report = StatusReport.Build(engine.Layout, snapshot, engine.Config, App);
        var gpu = report.Devices.Single(d => d.Id == SimulationBench.GpuId);

        // 狀態網頁依角色取第一個感測器，所以每個角色在一張卡上只能有一個
        var memoryRoles = new[] { SensorRole.GpuMemoryUsed, SensorRole.GpuMemoryTotal, SensorRole.GpuSharedMemoryUsed, SensorRole.GpuSharedMemoryTotal };
        Assert.All(memoryRoles, role => Assert.True(gpu.Sensors.Count(s => s.Role == role) <= 1, $"{role} 重複"));

        var used = gpu.Sensors.Single(s => s.Role == SensorRole.GpuMemoryUsed);
        var total = gpu.Sensors.Single(s => s.Role == SensorRole.GpuMemoryTotal);
        var shared = gpu.Sensors.Single(s => s.Role == SensorRole.GpuSharedMemoryUsed);
        Assert.Equal("MB", used.Unit);
        Assert.Equal("MB", total.Unit);
        Assert.Equal("MB", shared.Unit);
        Assert.NotNull(used.Value);
        Assert.InRange(used.Value!.Value, 1, total.Value!.Value);
        Assert.True(shared.Value > 0);
        Assert.DoesNotContain(gpu.Sensors, s => s.Role == SensorRole.GpuSharedMemoryTotal);
    }

    [Fact]
    public void BeforeFirstTickValuesAreNull()
    {
        using var hub = new HardwareHub(new IHardwareProvider[] { new SimulatedProvider() }, NullLog.Instance);
        var engine = CreateEngine(hub);
        engine.Initialize();

        var report = StatusReport.Build(engine.Layout, snapshot: null, engine.Config, App);

        Assert.Null(report.TimeUtc);
        Assert.Equal(0, report.Sequence);
        Assert.NotEmpty(report.Devices);
        Assert.All(report.Devices.SelectMany(d => d.Sensors), s => Assert.Null(s.Value));
        Assert.Empty(report.Alerts);
        using var doc = JsonDocument.Parse(report.ToUtf8Json());
        Assert.False(doc.RootElement.TryGetProperty("timeUtc", out _));
    }

    [Fact]
    public void NonFiniteNumbersBecomeNull()
    {
        var device = new DeviceInfo(
            "dev",
            "裝置",
            DeviceKind.Gpu,
            null,
            new[] { new SensorInfo("dev/t", "溫度", SensorKind.Temperature, SensorRole.GpuCoreTemperature, 10, "°C", "測試", "dev") },
            new[] { new FanInfo("dev/fan", "風扇", "dev", true, 30, 100, false, null, null) },
            new[] { new PowerLimitInfo("dev/limit", "功耗上限", "dev", true, 100, 400, 350, 350, null) },
            Array.Empty<PowerModeInfo>());
        var layout = new HardwareLayout(1, new[] { device }, Array.Empty<ProviderInfo>());
        var constraint = new ConstraintStatus("dev/t", "溫度", SensorRole.GpuCoreTemperature, double.NaN, 78, 90, double.PositiveInfinity, double.NaN, null, 40, double.NaN, 0, 0, Governing: true, Stale: false);
        var smart = new SmartOutput(double.NaN, false, false, false, "dev/t", double.NaN, double.NaN, new[] { constraint }, "測試", double.NegativeInfinity);
        var snapshot = new EngineSnapshot(
            DateTime.UtcNow,
            double.NaN,
            7,
            1,
            new Dictionary<string, SensorSample> { ["dev/t"] = new(double.NaN, double.NegativeInfinity, 55.123456) },
            new[] { new FanState("dev/fan", FanControlMode.Smart, true, double.NaN, null, null, false, "測試", null, smart, double.PositiveInfinity, null) },
            new[] { new PowerLimitState("dev/limit", PowerLimitMode.Smart, double.NaN, 120.5, true, false, null, "測試", null) },
            Array.Empty<PowerModeState>(),
            Array.Empty<EngineAlert>(),
            null,
            Array.Empty<FanSyncState>());

        var report = StatusReport.Build(layout, snapshot, new AppConfig(), App);
        var json = report.ToUtf8Json(); // NaN 會讓序列化擲出例外

        var sensor = report.Devices[0].Sensors[0];
        Assert.Null(sensor.Value);
        Assert.Null(sensor.Min);
        Assert.Equal(55.123, sensor.Max);
        var fan = report.Devices[0].Fans[0];
        Assert.Null(fan.CommandedPercent);
        Assert.Null(fan.DemandPercent);
        Assert.Null(fan.Smart!.Demand);
        Assert.Null(fan.Smart.OwnDemand);
        Assert.Equal("溫度", fan.Smart.GoverningName);
        Assert.Null(fan.Smart.Constraints[0].Temperature);
        Assert.Null(fan.Smart.Constraints[0].Predicted);
        Assert.Null(report.TickMilliseconds);
        Assert.Null(report.Devices[0].PowerLimits[0].LimitWatts);
        Assert.Equal(120.5, report.Devices[0].PowerLimits[0].DrawWatts);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }
}

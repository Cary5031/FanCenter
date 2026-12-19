using System.Text;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Simulation;

/// <summary>
/// 閉迴路模擬評測：在模擬硬體上以同一份負載腳本跑完整的控制引擎，
/// 用來比較「原廠自動曲線」與「智慧控溫」，也作為自動化測試的基礎。
/// </summary>
public static class SimulationBench
{
    public const string GpuId = "gpu:sim-rtx-3090#0";
    public const string Memory = GpuId + "/memory";
    public const string HotSpot = GpuId + "/hotspot";
    public const string Core = GpuId + "/core";
    public const string GpuPower = GpuId + "/power";
    public const string GpuFanDuty = GpuId + "/fan1-duty";
    public const string GpuFanRpm = GpuId + "/fan1-rpm";
    public const string GpuFan = GpuId + "/fan/1";
    public const string PowerLimit = GpuId + "/power-limit";
    public const string CpuTemp = "cpu:sim-cpu#0/temp";
    public const string CpuFanDuty = "mb:sim-board/cpu-duty";
    public const string CaseFanDuty = "mb:sim-board/case1-duty";
    public const string CaseTemp = "mb:sim-board/system";

    public static BenchRun Run(
        string name,
        Action<AppConfig, HardwareRegistry>? configure,
        double seconds,
        WorkloadScript? script = null,
        double step = 1.0,
        ModelStore? models = null,
        Action<EngineSnapshot>? observe = null,
        SimulatedProvider? provider = null)
    {
        var sim = provider ?? new SimulatedProvider(script);
        using var hub = new HardwareHub(new IHardwareProvider[] { sim }, NullLog.Instance);
        using var engine = new ControlEngine(hub, new AppConfig(), models ?? new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
        engine.Initialize();
        if (configure is not null)
        {
            engine.UpdateConfig(configure);
        }

        var run = new BenchRun(name, step);
        var start = DateTime.UtcNow;
        for (var t = step; t <= seconds + 1e-9; t += step)
        {
            if (engine.Step(start.AddSeconds(t)) is not { } snapshot)
            {
                continue;
            }

            run.Add(t, snapshot);
            observe?.Invoke(snapshot);
        }

        engine.Shutdown();
        return run;
    }

    /// <summary>原廠行為：全部交給硬體自動（模擬的原廠 GPU 曲線看核心溫度）。</summary>
    public static void Stock(AppConfig config, HardwareRegistry registry) => ConfigFactory.DisableAll(config);

    /// <summary>智慧控溫；可選智慧功耗調節與 GPU 風扇轉速上限（噪音上限）。</summary>
    public static Action<AppConfig, HardwareRegistry> Smart(AcousticProfile profile, bool power = true, double? gpuFanCeiling = null) => (config, registry) =>
    {
        ConfigFactory.EnableSmart(config, registry, profile, power);
        if (gpuFanCeiling is double ceiling)
        {
            foreach (var fan in registry.Fans.Where(f => f.Device.Kind == DeviceKind.Gpu))
            {
                config.Fans[fan.Id].MaxPercent = ceiling;
            }
        }
    };

    /// <summary>以表格比較多次執行（每個負載階段）。</summary>
    public static string Compare(IReadOnlyList<BenchRun> runs)
    {
        var sb = new StringBuilder();
        var phases = runs[0].Samples.Select(s => s.Phase).Where(p => p is not null).Distinct().ToList();
        foreach (var phase in phases)
        {
            var nameWidth = runs.Max(r => TextWidth.Of(r.Name)) + 2;
            sb.AppendLine($"── {phase} ──");
            sb.AppendLine("  " + TextWidth.PadRight("設定", nameWidth) + string.Concat(
                new[] { "記憶體max", "記憶體avg", "熱點max", "核心max", "風扇avg", "風扇變動", "功耗avg", "上限min", "機殼扇avg", "機殼溫avg" }
                    .Select(h => TextWidth.PadLeft(h, 11))));
            foreach (var run in runs)
            {
                var settle = Math.Min(60, run.Samples.Where(s => s.Phase == phase).Select(s => s.PhaseTime).DefaultIfEmpty(0).Max() / 2);
                sb.AppendLine(
                    "  " + TextWidth.PadRight(run.Name, nameWidth) +
                    Cell(run.Max(Memory, phase), "0.0", "°C") +
                    Cell(run.Mean(Memory, phase, settle), "0.0", "°C") +
                    Cell(run.Max(HotSpot, phase), "0.0", "°C") +
                    Cell(run.Max(Core, phase), "0.0", "°C") +
                    Cell(run.Mean(GpuFanDuty, phase), "0", "%") +
                    Cell(run.Travel(GpuFanDuty, phase), "0", "%") +
                    Cell(run.Mean(GpuPower, phase), "0", "W") +
                    Cell(run.Min(BenchRun.PowerLimitOf(PowerLimit), phase), "0", "W") +
                    Cell(run.Mean(CaseFanDuty, phase), "0", "%") +
                    Cell(run.Mean(CaseTemp, phase), "0.0", "°C"));
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string Cell(double value, string format, string unit) =>
        TextWidth.PadLeft(double.IsNaN(value) ? "-" : value.ToString(format, System.Globalization.CultureInfo.InvariantCulture) + unit, 11);
}

public sealed class BenchRun
{
    private readonly List<Sample> _samples = new();
    private string? _currentPhase;
    private double _phaseStart;

    public BenchRun(string name, double step)
    {
        Name = name;
        Step = step;
    }

    public string Name { get; }

    public double Step { get; }

    public IReadOnlyList<Sample> Samples => _samples;

    public sealed record Sample(double Time, string? Phase, double PhaseTime, EngineSnapshot Snapshot);

    public static Func<EngineSnapshot, double?> SensorOf(string sensorId) => s => s.Value(sensorId);

    public static Func<EngineSnapshot, double?> PowerLimitOf(string channelId) =>
        s => s.PowerLimits.FirstOrDefault(p => p.ChannelId == channelId)?.LimitWatts;

    public static Func<EngineSnapshot, double?> FanCommandOf(string fanId) =>
        s => s.Fans.FirstOrDefault(f => f.FanId == fanId)?.CommandedPercent;

    internal void Add(double time, EngineSnapshot snapshot)
    {
        if (snapshot.SimulationPhase != _currentPhase)
        {
            _currentPhase = snapshot.SimulationPhase;
            _phaseStart = time;
        }

        _samples.Add(new Sample(time, snapshot.SimulationPhase, time - _phaseStart, snapshot));
    }

    /// <summary>取值；可限定負載階段，並略過該階段開始後的前 <paramref name="minPhaseTime"/> 秒（只看穩態）。</summary>
    public List<double> Values(Func<EngineSnapshot, double?> selector, string? phase = null, double minPhaseTime = 0) =>
        _samples
            .Where(s => (phase is null || s.Phase == phase) && s.PhaseTime >= minPhaseTime)
            .Select(s => selector(s.Snapshot))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();

    public double Max(string sensorId, string? phase = null, double minPhaseTime = 0) => Max(SensorOf(sensorId), phase, minPhaseTime);

    public double Max(Func<EngineSnapshot, double?> selector, string? phase = null, double minPhaseTime = 0) =>
        Values(selector, phase, minPhaseTime).DefaultIfEmpty(double.NaN).Max();

    public double Min(Func<EngineSnapshot, double?> selector, string? phase = null, double minPhaseTime = 0) =>
        Values(selector, phase, minPhaseTime).DefaultIfEmpty(double.NaN).Min();

    public double Mean(string sensorId, string? phase = null, double minPhaseTime = 0) => Mean(SensorOf(sensorId), phase, minPhaseTime);

    public double Mean(Func<EngineSnapshot, double?> selector, string? phase = null, double minPhaseTime = 0) =>
        Values(selector, phase, minPhaseTime).DefaultIfEmpty(double.NaN).Average();

    public double SecondsAbove(string sensorId, double threshold, string? phase = null) =>
        Values(SensorOf(sensorId), phase).Count(v => v > threshold) * Step;

    /// <summary>總變動量 Σ|Δ|：衡量風扇忽快忽慢的程度（越小越安靜穩定）。</summary>
    public double Travel(string sensorId, string? phase = null, double minPhaseTime = 0) => Travel(SensorOf(sensorId), phase, minPhaseTime);

    public double Travel(Func<EngineSnapshot, double?> selector, string? phase = null, double minPhaseTime = 0)
    {
        var values = Values(selector, phase, minPhaseTime);
        double travel = 0;
        for (var i = 1; i < values.Count; i++)
        {
            travel += Math.Abs(values[i] - values[i - 1]);
        }

        return travel;
    }
}

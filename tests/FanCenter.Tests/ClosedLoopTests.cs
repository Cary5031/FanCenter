using System.Text.Json;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>同一份負載腳本跑一次「原廠／智慧／智慧＋功耗調節」，供多個測試共用。</summary>
public sealed class BenchFixture
{
    public const string Gaming = "遊戲";
    public const string Ai = "AI 推論（LLM）";
    public const string Render = "3D 算圖";

    public BenchFixture()
    {
        var seconds = WorkloadScript.Demo.TotalSeconds;
        Stock = SimulationBench.Run("stock", SimulationBench.Stock, seconds);
        Smart = SimulationBench.Run("smart", SimulationBench.Smart(AcousticProfile.Balanced, power: false), seconds);
        SmartPower = SimulationBench.Run("smart+power", SimulationBench.Smart(AcousticProfile.Balanced, power: true, gpuFanCeiling: 70), seconds);
    }

    public BenchRun Stock { get; }

    public BenchRun Smart { get; }

    public BenchRun SmartPower { get; }
}

public class ClosedLoopTests : IClassFixture<BenchFixture>
{
    private readonly BenchFixture _bench;

    public ClosedLoopTests(BenchFixture bench) => _bench = bench;

    [Fact]
    public void SmartControlKeepsAiMemoryFarCoolerThanStock()
    {
        var stock = _bench.Stock.Mean(SimulationBench.Memory, BenchFixture.Ai, 60);
        var smart = _bench.Smart.Mean(SimulationBench.Memory, BenchFixture.Ai, 60);
        Assert.True(smart < stock - 5, $"AI 記憶體平均：原廠 {stock:0.0}°C，智慧 {smart:0.0}°C");
    }

    [Fact]
    public void PowerGovernorHoldsMemoryTargetUnderFanNoiseCap()
    {
        var memory = _bench.SmartPower.Mean(SimulationBench.Memory, BenchFixture.Ai, 60);
        var fanMax = _bench.SmartPower.Max(SimulationBench.GpuFanDuty, BenchFixture.Ai);
        var limitMin = _bench.SmartPower.Min(BenchRun.PowerLimitOf(SimulationBench.PowerLimit), BenchFixture.Ai);
        Assert.True(memory <= 96, $"AI 記憶體平均 {memory:0.0}°C（目標 94）");
        Assert.True(fanMax <= 71, $"風扇最高 {fanMax:0}%（上限 70%）");
        Assert.True(limitMin < 350, "功耗上限應該被調低");
        Assert.True(limitMin >= 227, $"功耗上限 {limitMin:0} W 低於智慧模式下限");
    }

    [Fact]
    public void PowerIsRestoredWhenLoadEnds()
    {
        var last = _bench.SmartPower.Samples
            .Where(s => s.Phase == BenchFixture.Render)
            .Select(s => BenchRun.PowerLimitOf(SimulationBench.PowerLimit)(s.Snapshot))
            .Last();
        Assert.True(last >= 290, $"3D 階段結束時功耗上限 {last:0} W，遊戲類負載不該長期被壓低");
    }

    [Theory]
    [InlineData(BenchFixture.Gaming, 92.0, 82.0)]
    [InlineData(BenchFixture.Render, 91.0, 81.0)]
    public void HotspotAndCoreStayNearTarget(string phase, double hotspotLimit, double coreLimit)
    {
        var hotspot = _bench.Smart.Max(SimulationBench.HotSpot, phase);
        var core = _bench.Smart.Max(SimulationBench.Core, phase);
        Assert.True(hotspot <= hotspotLimit, $"{phase} 熱點最高 {hotspot:0.0}°C（目標 88）");
        Assert.True(core <= coreLimit, $"{phase} 核心最高 {core:0.0}°C（目標 78）");
    }

    [Theory]
    [InlineData(BenchFixture.Gaming)]
    [InlineData(BenchFixture.Render)]
    public void SmartControlIsQuieterThanStockForGames(string phase)
    {
        var stock = _bench.Stock.Mean(SimulationBench.GpuFanDuty, phase);
        var smart = _bench.Smart.Mean(SimulationBench.GpuFanDuty, phase);
        Assert.True(smart < stock, $"{phase} 平均風扇：原廠 {stock:0}%，智慧 {smart:0}%");
    }

    [Theory]
    [InlineData(BenchFixture.Gaming)]
    [InlineData(BenchFixture.Ai)]
    [InlineData(BenchFixture.Render)]
    public void FanDoesNotHunt(string phase)
    {
        var travel = _bench.Smart.Travel(SimulationBench.GpuFanDuty, phase);
        var withPower = _bench.SmartPower.Travel(SimulationBench.GpuFanDuty, phase);
        Assert.True(travel <= 100, $"{phase} 風扇總變動 {travel:0}%");
        Assert.True(withPower <= 100, $"{phase}（功耗調節）風扇總變動 {withPower:0}%");
    }

    [Fact]
    public void NothingEverReachesHardLimits()
    {
        foreach (var run in new[] { _bench.Smart, _bench.SmartPower })
        {
            Assert.True(run.Max(SimulationBench.HotSpot) < SmartTuningTable.HardLimit(SensorRole.GpuHotSpotTemperature));
            Assert.True(run.Max(SimulationBench.Memory) < SmartTuningTable.HardLimit(SensorRole.GpuMemoryTemperature));
            Assert.True(run.Max(SimulationBench.Core) < SmartTuningTable.HardLimit(SensorRole.GpuCoreTemperature));
        }
    }
}

/// <summary>
/// 實機回歸（v1.6.1）：外接 RTX 3090 跑 LLM 推論（幾秒一次的突發負載），學到的熱點模型偏樂觀
/// （可信度 1.00，預測的穩態卻比實際低十幾度）。目標 90°C 時舊版風扇轉不夠快，熱點衝到 95–97°C，
/// 同一張卡的兩個風扇也各轉各的。這裡用散熱較差的外接卡模擬＋同樣偏樂觀的模型重現。
/// </summary>
public class OptimisticModelRegressionTests
{
    private const string Fan1 = SimulationBench.GpuId + "/fan/1";
    private const string Fan2 = SimulationBench.GpuId + "/fan/2";

    /// <summary>LLM 推論：生成時功耗高、讀提示與等待時低，每段 3–8 秒交替；中間穿插閒置與一段穩定負載。</summary>
    private static WorkloadScript LlmBursts()
    {
        var rng = new Random(7);
        var phases = new List<WorkloadPhase> { new(90, "閒置", 0.08, 0.05, 0.06) };
        void Bursts(string name, double seconds, double high, double highMemory, double low, double lowMemory)
        {
            for (var t = 0.0; t < seconds;)
            {
                var hi = rng.Next(3, 9);
                var lo = rng.Next(3, 9);
                phases.Add(new(hi, name, high, highMemory, 0.12));
                phases.Add(new(lo, name, low, lowMemory, 0.10));
                t += hi + lo;
            }
        }

        Bursts("LLM", 900, 0.62, 0.25, 0.40, 0.20);
        phases.Add(new(150, "閒置2", 0.08, 0.05, 0.06));
        Bursts("LLM2", 600, 0.78, 0.30, 0.55, 0.25);
        phases.Add(new(150, "閒置3", 0.08, 0.05, 0.06));
        phases.Add(new(400, "STEADY", 0.62, 0.25, 0.12));
        phases.Add(new(150, "閒置4", 0.08, 0.05, 0.06));
        return new WorkloadScript(phases);
    }

    /// <summary>偏樂觀的熱點／核心模型（γ=1、樣本充足、誤差小，所以可信度 1.00），兩個風扇各學到一份略有不同的模型。</summary>
    private static string WriteOptimisticModels()
    {
        static SteadyStateModelState Model(params double[] theta) => new()
        {
            Samples = 2400,
            MinPower = 8,
            MaxPower = 335,
            MinDuty = 0.3,
            MaxDuty = 0.9,
            Candidates =
            {
                new SteadyStateModelState.CandidateState
                {
                    Gamma = 1,
                    Mse = 0.2,
                    Updates = 2400,
                    Theta = theta,
                    Covariance = new[] { 0.05, 0, 0, 0, 0.05, 0, 0, 0, 0.05 },
                },
            },
        };

        var models = new Dictionary<string, SteadyStateModelState>
        {
            [$"{Fan1}|{SimulationBench.HotSpot}"] = Model(25.5, 6.3, 10.6),
            [$"{Fan2}|{SimulationBench.HotSpot}"] = Model(22.7, 5.6, 10.8),
            [$"{Fan1}|{SimulationBench.Core}"] = Model(18, 0, 1),
            [$"{Fan2}|{SimulationBench.Core}"] = Model(14, -3, 1.1),
        };
        var path = Path.Combine(Path.GetTempPath(), "fancenter-optimistic-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(models));
        return path;
    }

    /// <summary>和實機相同的設定：效能模式、含功耗調節、GPU 風扇最低 30%、熱點與記憶體目標 90°C、核心 89°C。</summary>
    private static void Configure(AppConfig config, HardwareRegistry registry)
    {
        ConfigFactory.EnableSmart(config, registry, AcousticProfile.Performance, includePower: true);
        foreach (var fan in new[] { Fan1, Fan2 })
        {
            var fc = config.Fans[fan];
            fc.MinPercent = 30;
            foreach (var c in fc.Smart.Constraints)
            {
                ConfigFactory.SetTarget(c, c.Role == SensorRole.GpuCoreTemperature ? 89 : 90, AcousticProfile.Performance);
            }
        }
    }

    [Fact]
    public void OptimisticModelStillHoldsTheTargetUnderLlmBursts()
    {
        var path = WriteOptimisticModels();
        try
        {
            var script = LlmBursts();
            var plant = new GpuThermalPlant { G0 = 0.5, G1 = 12, DieResistance = 0.03, HotSpotResistance = 0.1 };
            var corrected = false;
            var run = SimulationBench.Run(
                "egpu",
                Configure,
                script.TotalSeconds,
                script,
                models: new ModelStore(path),
                observe: s => corrected |= s.Fans.Any(f => f.Smart?.Summary?.Contains("模型修正", StringComparison.Ordinal) == true),
                provider: new SimulatedProvider(script, gpu: plant));

            var hot = BenchRun.SensorOf(SimulationBench.HotSpot);
            var fan1 = BenchRun.FanCommandOf(Fan1);
            var fan2 = BenchRun.FanCommandOf(Fan2);
            string Stats(string phase) =>
                $"{phase}：熱點最高 {run.Max(hot, phase):0.0}°C，超過 92°C {run.SecondsAbove(SimulationBench.HotSpot, 92, phase):0} 秒，" +
                $"後段平均 {run.Mean(hot, phase, 200):0.0}°C，風扇 {run.Mean(fan1, phase):0}%／{run.Mean(fan2, phase):0}%，" +
                $"變動 {run.Travel(fan1, phase):0}／{run.Travel(fan2, phase):0}";

            Assert.True(run.Max(hot, "LLM") <= 92, Stats("LLM"));
            Assert.True(run.Max(hot, "LLM2") <= 93.5, Stats("LLM2"));
            Assert.True(run.SecondsAbove(SimulationBench.HotSpot, 92, "LLM2") <= 20, Stats("LLM2"));
            Assert.True(run.Mean(hot, "STEADY", 200) is >= 87 and <= 91, Stats("STEADY"));
            Assert.True(corrected, "狀態摘要應顯示模型修正");

            // 同一張卡的兩個風扇一起轉（舊版各依自己的模型，轉速差很多）
            var gap = run.Samples
                .Where(s => s.Phase is "LLM" or "LLM2" or "STEADY")
                .Select(s => Math.Abs((fan1(s.Snapshot) ?? 0) - (fan2(s.Snapshot) ?? 0)))
                .Average();
            Assert.True(gap <= 3, $"兩個風扇平均相差 {gap:0.0}%；{Stats("LLM")}；{Stats("LLM2")}");
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class LearningTests
{
    [Fact]
    public void LearnedModelsCarryOverBetweenSessions()
    {
        var path = Path.Combine(Path.GetTempPath(), "fancenter-models-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var seconds = WorkloadScript.Demo.TotalSeconds;
            var first = new ModelStore(path);
            SimulationBench.Run("first", SimulationBench.Smart(AcousticProfile.Balanced, power: false), seconds, models: first);
            Assert.True(File.Exists(path), "結束時應儲存學到的模型");

            var second = new ModelStore(path);
            Assert.True(second.Count > 0);
            var model = second.GetOrCreate($"{SimulationBench.GpuFan}|{SimulationBench.HotSpot}", SensorRole.GpuHotSpotTemperature);
            Assert.True(model.Samples > 0, "熱點模型應該有學習樣本");
        }
        finally
        {
            File.Delete(path);
        }
    }
}

using FanCenter.Core.Config;
using FanCenter.Core.Control;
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

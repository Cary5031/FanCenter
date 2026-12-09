using FanCenter.Core.Control;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>
/// 熱模型的物理限制與發散保護。資料來自 RTX 3090 跑 LLM 推論的實際狀況：
/// 板卡功耗與記憶體控制器負載高度相關，舊版學出「記憶體負載讓熱點大幅升溫」的熱點模型，
/// 核心模型則沿著限制邊界發散到 10⁹。
/// </summary>
public class ThermalModelBoundsTests
{
    private static double Rise(double[] theta, double gamma, double power, double load, double duty) =>
        (((theta[0] * power / 100) + (theta[1] * load)) * SteadyStateModel.G(duty, gamma)) + theta[2];

    /// <summary>
    /// 長時間閒置（功耗固定、記憶體負載 0、最低轉速）與 AI 負載（功耗與記憶體負載相關）交替。
    /// 閒置期間記憶體係數完全沒有激勵，遺忘因子讓它的共變異數一路累積；負載一來參數就大幅跳動。
    /// 舊版在這個情境下核心模型的一個候選發散到 10⁹、熱點模型學出正的記憶體係數。
    /// </summary>
    private static void FeedIdleAndInference(SteadyStateModel model, Func<double, double, double, double> truth, int cycles, int idle, int busy, int seed)
    {
        var random = new Random(seed);
        for (var c = 0; c < cycles; c++)
        {
            for (var i = 0; i < idle; i++)
            {
                var p = 93 + random.NextDouble();
                model.Observe(p, 0, 0.3, truth(p, 0, 0.3) + (random.NextDouble() - 0.5));
            }

            for (var i = 0; i < busy; i++)
            {
                var m = 0.5 + (0.45 * random.NextDouble());
                var p = 180 + (140 * m) + ((random.NextDouble() - 0.5) * 20);
                var u = 0.6 + (0.4 * random.NextDouble());
                model.Observe(p, m, u, truth(p, m, u) + (random.NextDouble() - 0.5));
            }
        }
    }

    /// <summary>AI 推論的準穩態樣本：記憶體負載跟著功耗走，溫度由「真正的」模型產生。</summary>
    private static void FeedCorrelated(SteadyStateModel model, double[] truth, double gamma, int count, int seed)
    {
        var random = new Random(seed);
        for (var i = 0; i < count; i++)
        {
            var load = 0.4 + (0.6 * random.NextDouble());
            var power = (150 * load) + 60 + (random.NextDouble() * 20) - 10;
            var duty = 0.3 + (0.7 * random.NextDouble());
            var noise = (random.NextDouble() - 0.5) * 2;
            model.Observe(power, load, duty, Rise(truth, gamma, power, load, duty) + noise);
        }
    }

    [Fact]
    public void ConstraintMovesAlongTheLeastCertainDirection()
    {
        var rls = new RecursiveLeastSquares(new[] { 0.0, 10.0 }, new[] { 1.0, 1.0 });
        rls.Import(new[] { 0.0, 10.0 }, new[] { 100.0, 99.0, 99.0, 100.0 });

        Assert.True(rls.Constrain(stackalloc double[] { 0, 1 }, 5));

        // θ1 夾到上限；資料已確定的組合 θ0 − θ1 幾乎不變，調整落在不確定的 θ0 + θ1 方向
        Assert.Equal(5, rls.Theta[1], 6);
        Assert.Equal(-10, rls.Theta[0] - rls.Theta[1], 1);
        Assert.False(rls.Constrain(stackalloc double[] { 0, 1 }, 5));
    }

    [Fact]
    public void HotSpotModelCannotBlameMemoryLoadForHeat()
    {
        var prior = SmartTuningTable.PriorFor(SensorRole.GpuHotSpotTemperature);
        var model = new SteadyStateModel(prior);

        // 真正的熱源是功耗；記憶體負載只是跟著功耗一起變
        FeedCorrelated(model, new[] { 70.0, 0, 12 }, 4, 3000, seed: 1);

        foreach (var c in model.Export().Candidates)
        {
            Assert.InRange(c.Theta[1], (prior.MemoryFloorRatio * c.Theta[0]) - 1e-6, (prior.MemoryCeilingRatio * c.Theta[0]) + 1e-6);
        }

        // 150 W、記憶體負載 100%：模型不應該要求超過全速才能把熱點壓在 82°C（環境 26°C）
        var required = model.RequiredDuty(150, 1.0, 82 - 26);
        Assert.NotNull(required);
        Assert.True(required < 1, $"150 W 時所需轉速 {required:0.00}");
    }

    [Fact]
    public void LongIdleBetweenInferenceRunsDoesNotDivergeTheCoreModel()
    {
        var prior = SmartTuningTable.PriorFor(SensorRole.GpuCoreTemperature);
        var model = new SteadyStateModel(prior);
        double Truth(double p, double m, double u) => ((0.30 * p) - (30 * m)) * SteadyStateModel.G(u, 3);

        FeedIdleAndInference(model, Truth, cycles: 10, idle: 1500, busy: 60, seed: 7);

        foreach (var c in model.Export().Candidates)
        {
            Assert.All(c.Theta, t => Assert.True(double.IsFinite(t)));
            Assert.True(c.Theta[0] <= prior.ThetaPower * SteadyStateModel.DivergenceFactor * 3, $"γ={c.Gamma} θP={c.Theta[0]:G4}");
            Assert.InRange(c.Theta[1], (prior.MemoryFloorRatio * c.Theta[0]) - 1e-6, (prior.MemoryCeilingRatio * c.Theta[0]) + 1e-6);
            Assert.True(Math.Sqrt(c.Mse) < 50, $"γ={c.Gamma} 誤差 {Math.Sqrt(c.Mse):G4}°C");
        }

        // 在學過的工作點上仍然準確，模型可信
        Assert.True(model.Confidence > 0.5, $"可信度 {model.Confidence:0.00}");
        Assert.InRange(model.PredictRise(250, 0.7, 0.8), Truth(250, 0.7, 0.8) - 3, Truth(250, 0.7, 0.8) + 3);
        Assert.InRange(model.PredictRise(93, 0, 0.3), Truth(93, 0, 0.3) - 3, Truth(93, 0, 0.3) + 3);
    }

    [Fact]
    public void LongIdleBetweenInferenceRunsKeepsTheHotSpotMemoryTermSmall()
    {
        var prior = SmartTuningTable.PriorFor(SensorRole.GpuHotSpotTemperature);
        var model = new SteadyStateModel(prior);
        double Truth(double p, double m, double u) => (((0.45 * p) - (10 * m)) * SteadyStateModel.G(u, 3)) + 6;

        FeedIdleAndInference(model, Truth, cycles: 40, idle: 400, busy: 20, seed: 9);

        foreach (var c in model.Export().Candidates)
        {
            Assert.True(c.Theta[1] <= (prior.MemoryCeilingRatio * c.Theta[0]) + 1e-6, $"γ={c.Gamma} θM={c.Theta[1]:0.0}");
        }

        Assert.InRange(model.PredictRise(250, 0.7, 0.8), Truth(250, 0.7, 0.8) - 3, Truth(250, 0.7, 0.8) + 3);
    }

    [Fact]
    public void DivergedModelFromOlderVersionIsDiscardedOnLoad()
    {
        // 實機 models.json 裡的 RTX 3090 核心模型（四個候選全部發散）
        var state = new SteadyStateModelState
        {
            Samples = 3213,
            MinPower = 92.7,
            MaxPower = 312,
            MinDuty = 0.3,
            MaxDuty = 1,
            Candidates =
            {
                Candidate(1, new[] { 1549254311.199, -2323881466.798, -15 }, 62.73),
                Candidate(2, new[] { 1955360.452, 2230249.187, -15 }, 115.95),
                Candidate(4, new[] { 17028.469, 107131.807, -15 }, 74.51),
                Candidate(8, new[] { 3265.979, -2466.192, -15 }, 86.77),
            },
        };

        var model = SteadyStateModel.Import(state, SmartTuningTable.PriorFor(SensorRole.GpuCoreTemperature));

        Assert.Equal(0, model.Samples);
        Assert.Equal(0, model.Confidence);
        Assert.Equal(4, model.Resets);
        Assert.All(model.Theta, t => Assert.InRange(t, -100, 100));
    }

    [Fact]
    public void ImplausibleCandidateIsDroppedWhileValidOnesAreKept()
    {
        // 實機 models.json 裡的 RTX 3090 熱點模型：γ=8 的記憶體係數 343 遠超過上限，其餘合理
        var state = new SteadyStateModelState
        {
            Samples = 3299,
            MinPower = 92.7,
            MaxPower = 312.5,
            MinDuty = 0.3,
            MaxDuty = 1,
            Candidates =
            {
                Candidate(1, new[] { 148.31, -222.465, -4.189 }, 82.70),
                Candidate(2, new[] { 123.154, -184.731, -11.362 }, 86.33),
                Candidate(4, new[] { 79.607, -29.678, 10.306 }, 2.62),
                Candidate(8, new[] { 63.807, 343.65, 14.746 }, 1.20),
            },
        };

        var model = SteadyStateModel.Import(state, SmartTuningTable.PriorFor(SensorRole.GpuHotSpotTemperature));

        Assert.Equal(3299, model.Samples);
        Assert.Equal(1, model.Resets);
        Assert.Equal(4, model.Gamma);
        Assert.Equal(79.607, model.Theta[0], 3);
    }

    [Fact]
    public void FeedforwardHoldsMemoryLoadPeaksOnlyForMemoryModels()
    {
        var hotSpot = new SteadyStateModel(SmartTuningTable.PriorFor(SensorRole.GpuHotSpotTemperature));
        var memory = new SteadyStateModel(SmartTuningTable.PriorFor(SensorRole.GpuMemoryTemperature));

        // 推論的記憶體負載剛從 90% 掉到 20%：熱點跟著目前值，記憶體接面保留峰值（熱浸）
        Assert.Equal(0.2, SmartFanController.FeedforwardLoad(hotSpot, current: 0.2, hold: 0.9));
        Assert.Equal(0.9, SmartFanController.FeedforwardLoad(memory, current: 0.2, hold: 0.9));
    }

    private static SteadyStateModelState.CandidateState Candidate(double gamma, double[] theta, double mse) => new()
    {
        Gamma = gamma,
        Mse = mse,
        Updates = 3000,
        Theta = theta,
        Covariance = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 },
    };
}

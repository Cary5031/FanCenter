using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>
/// 模型修正：學到的模型太樂觀（實測比模型熱）時，控制器要自己發現並修正，
/// 模型準確時則完全不動。以一階熱系統做閉迴路：真實穩態＝模型穩態＋<see cref="Loop.Bias"/>。
/// </summary>
public class ModelCorrectionTests
{
    private const double Ambient = 26;
    private const string FanId = "fan";
    private const string SensorId = "hot";

    /// <summary>學到的模型（γ=2）：熱點溫升＝25°C/100W × g(u) ＋ 8。</summary>
    private static double ModelRise(double powerW, double duty01) => (25 * powerW / 100 * SteadyStateModel.G(duty01, 2)) + 8;

    /// <summary>模型已經學好（信心度 1）的模型庫。</summary>
    private static ModelStore TrainedModels()
    {
        var store = new ModelStore(null);
        var model = store.GetOrCreate($"{FanId}|{SensorId}", SensorRole.GpuHotSpotTemperature);
        for (var pass = 0; pass < 3; pass++)
        {
            foreach (var p in new[] { 40.0, 100, 160, 220, 280, 340 })
            {
                foreach (var u in new[] { 0.3, 0.5, 0.7, 0.9 })
                {
                    model.Observe(p, 0, u, ModelRise(p, u));
                }
            }
        }

        Assert.True(model.Confidence > 0.99, $"模型信心度 {model.Confidence:0.00}");
        return store;
    }

    private static ThermalConstraintConfig HotSpot() => new()
    {
        SensorId = SensorId,
        Role = SensorRole.GpuHotSpotTemperature,
        Label = "熱點",
        Target = 90,
        Critical = 102,
        UseModel = true,
    };

    /// <summary>智慧控制器＋一階熱系統（τ 60 秒）＋效能模式的風扇升降速限制。</summary>
    private sealed class Loop(ModelStore models)
    {
        private readonly SmartFanController _controller = new(FanId, models);
        private readonly ThermalConstraintConfig _config = HotSpot();

        public double Temperature { get; set; } = 50;

        public double Duty { get; private set; } = 30;

        /// <summary>真實系統比模型熱幾度（0＝模型準確）。</summary>
        public double Bias { get; set; }

        public SmartOutput Last { get; private set; } = null!;

        public double MaxTemperature { get; private set; }

        public double MaxCorrection { get; private set; }

        public ConstraintStatus Status => Last.Constraints.Single();

        public double Correction => Status.Correction;

        public void Run(int seconds, double powerW, double follow = 0)
        {
            for (var t = 0; t < seconds; t++)
            {
                Last = _controller.Compute(new SmartInput
                {
                    Dt = 1,
                    AppliedDuty = Duty,
                    MinDuty = 30,
                    MaxDuty = 100,
                    Ambient = Ambient,
                    Learning = false,
                    FollowDuty = follow,
                    Constraints = new[] { new ConstraintInput { Config = _config, Name = "熱點", Temperature = Temperature, PowerW = powerW, MemLoad01 = 0 } },
                });
                Duty = Math.Clamp(Last.Demand, Duty - 2.5, Duty + 15);
                var steady = Ambient + ModelRise(powerW, Duty / 100) + Bias;
                Temperature += (steady - Temperature) * (1 - Math.Exp(-1 / 60.0));
                MaxTemperature = Math.Max(MaxTemperature, Temperature);
                MaxCorrection = Math.Max(MaxCorrection, Correction);
            }
        }
    }

    [Fact]
    public void OptimisticModelIsCorrectedBeforeTheTemperatureRunsAway()
    {
        // 12/19 實機的情況：模型說 30% 轉速就夠（穩態約 81°C），實際會到 96°C——風扇停在最低轉速、熱點衝過目標
        var loop = new Loop(TrainedModels()) { Bias = 15 };
        loop.Run(900, powerW: 330);

        Assert.True(loop.MaxTemperature <= 93, $"最高 {loop.MaxTemperature:0.0}°C（目標 90）");
        Assert.InRange(loop.Temperature, 88, 91);
        Assert.True(loop.Correction >= 8, $"修正 {loop.Correction:0.0}°C（模型實際低估 15°C）");
        Assert.True(loop.Status.ModelConfidence < 0.5, $"模型被實測推翻，可信度應打折（{loop.Status.ModelConfidence:0.00}）");
        Assert.Contains("模型修正", loop.Last.Summary);
        Assert.True(loop.Duty > 38, $"轉速 {loop.Duty:0}%：真實系統需要約 43% 才能守住 90°C");
    }

    [Fact]
    public void AccurateModelIsLeftAlone()
    {
        var loop = new Loop(TrainedModels());
        loop.Run(600, powerW: 100);
        loop.Run(900, powerW: 400);
        Assert.True(loop.MaxTemperature <= 91, $"最高 {loop.MaxTemperature:0.0}°C");

        // 風扇被同組的風扇拉到全速：模型的穩態立刻變低、實際溫度要慢慢降，這段延遲不是模型錯誤
        loop.Run(180, powerW: 400, follow: 100);
        loop.Run(300, powerW: 400);

        // 負載結束：溫度在模型穩態之上、但正在下降
        loop.Run(600, powerW: 60);
        Assert.True(loop.MaxCorrection < 1, $"模型準確時不該修正（最大 {loop.MaxCorrection:0.0}°C）");
        Assert.True(loop.Status.ModelConfidence > 0.9);
    }

    [Fact]
    public void CorrectionIsKeptThroughIdleAndFadesOnceTheModelIsRightAgain()
    {
        var loop = new Loop(TrainedModels()) { Bias = 15 };
        loop.Run(900, powerW: 330);
        var learned = loop.Correction;
        Assert.True(learned >= 8, $"修正 {learned:0.0}°C");

        // 閒置：溫度遠低於目標，修正保留，下一次負載一來就直接用上
        loop.Run(900, powerW: 40);
        Assert.Equal(learned, loop.Correction, 6);

        // 散熱改善（例如清了灰塵）：真實系統變得和模型一樣，修正慢慢退掉
        loop.Bias = 0;
        loop.Run(900, powerW: 330);
        Assert.True(loop.Correction <= learned - 6, $"修正應該慢慢減少（{learned:0.0} → {loop.Correction:0.0}°C）");
        Assert.True(loop.Temperature >= 80, $"不應長期過度冷卻（{loop.Temperature:0.0}°C）");
    }

    [Fact]
    public void ModelCannotPullThePredictionBelowTheTemperatureNearTarget()
    {
        static ConstraintStatus Steady(double temperature)
        {
            var controller = new SmartFanController(FanId, TrainedModels());
            SmartOutput? output = null;
            for (var t = 0; t < 10; t++)
            {
                output = controller.Compute(new SmartInput
                {
                    Dt = 1,
                    AppliedDuty = 30,
                    MinDuty = 30,
                    MaxDuty = 100,
                    Ambient = Ambient,
                    Learning = false,
                    Constraints = new[] { new ConstraintInput { Config = HotSpot(), Name = "熱點", Temperature = temperature, PowerW = 330, MemLoad01 = 0 } },
                });
            }

            return output!.Constraints.Single();
        }

        // 模型認為 30% 轉速的穩態約 81°C：溫度 89.5°C 不降反持平，就不能再預測「等一下會降溫」
        var near = Steady(89.5);
        Assert.True(near.Predicted >= 89.5 - 1e-9, $"預測 {near.Predicted:0.0}°C");

        // 離目標還遠：照常採用模型的預測
        var far = Steady(85);
        Assert.True(far.Predicted < 84.5, $"預測 {far.Predicted:0.0}°C");
    }

    [Fact]
    public void FollowingAnotherFanAtFullSpeedCountsAsSaturated()
    {
        // 同卡的兩個風扇：一個自己到頂、另一個跟著到頂，功耗調節才看得到「全部風扇都飽和」
        var hot = new ThermalConstraintConfig { SensorId = "hot", Role = SensorRole.GpuHotSpotTemperature, Label = "熱點", Target = 90, Critical = 102, UseModel = false };
        SmartOutput Step(double follow) => new SmartFanController("fan", models: null).Compute(new SmartInput
        {
            Dt = 1,
            AppliedDuty = 50,
            MinDuty = 30,
            MaxDuty = 100,
            Ambient = Ambient,
            Learning = false,
            FollowDuty = follow,
            Constraints = new[] { new ConstraintInput { Config = hot, Name = "熱點", Temperature = 95 } },
        });

        var following = Step(100);
        Assert.Equal(100, following.Demand, 6);
        Assert.True(following.OwnDemand < 99, $"自己的需求 {following.OwnDemand:0}%");
        Assert.True(following.Saturated);

        var partly = Step(80);
        Assert.Equal(80, partly.Demand, 6);
        Assert.False(partly.Saturated);
    }
}

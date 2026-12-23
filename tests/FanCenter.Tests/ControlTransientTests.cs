using System.Text.Json;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>
/// 暫態與中斷：功耗變化、重新啟動、切換模式、漏讀一次，都不該讓控制器誤判模型錯誤或過熱。
/// 閉迴路使用實際的控制器與輸出整形；真實系統是一階熱系統，可以和模型不同。
/// </summary>
public class ControlTransientTests
{
    private const double Ambient = 26;

    private static double Rise(double thetaPower, double gamma, double bias, double power, double duty01) =>
        (thetaPower * power / 100 * SteadyStateModel.G(duty01, gamma)) + bias;

    /// <summary>直接指定參數的模型（可信度 1）。</summary>
    private static ModelStore Learned(SensorRole role, double gamma, double thetaPower, double bias)
    {
        var path = Path.Combine(Path.GetTempPath(), "fancenter-transient-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, SteadyStateModelState>
            {
                ["fan|s"] = new()
                {
                    Samples = 3000, MinPower = 5, MaxPower = 350, MinDuty = 0.2, MaxDuty = 1,
                    Candidates =
                    {
                        new SteadyStateModelState.CandidateState
                        {
                            Gamma = gamma, Mse = 0.05, Updates = 3000, Theta = new[] { thetaPower, 0, bias },
                            Covariance = new[] { 0.05, 0, 0, 0, 0.05, 0, 0, 0, 0.05 },
                        },
                    },
                },
            }));
            var store = new ModelStore(path);
            Assert.True(store.GetOrCreate("fan|s", role).Confidence > 0.99);
            return store;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class Loop
    {
        private readonly SensorRole _role;
        private readonly Func<double, double, double> _plantRise;
        private readonly double _tau;
        private readonly double _minDuty;
        private readonly OutputShaper _shaper = new();

        public Loop(SensorRole role, ModelStore models, Func<double, double, double> plantRise, double tau, double minDuty)
        {
            _role = role;
            _plantRise = plantRise;
            _tau = tau;
            _minDuty = minDuty;
            Controller = new SmartFanController("fan", models);
            Duty = minDuty;
            _shaper.Sync(minDuty);
        }

        public SmartFanController Controller { get; }

        public double Temperature { get; set; } = 45;

        public double Duty { get; private set; }

        public double MaxTemperature { get; set; }

        public double MaxCorrection { get; set; }

        public SmartOutput Last { get; private set; } = null!;

        public ConstraintStatus Status => Last.Constraints.Single();

        public SmartInput Input(double? temperature, double? power) => new()
        {
            Dt = 1,
            AppliedDuty = Duty,
            MinDuty = _minDuty,
            MaxDuty = 100,
            Ambient = Ambient,
            Learning = false,
            RateLimitedUp = _shaper.LastRateLimitedUp,
            Constraints = new[]
            {
                new ConstraintInput
                {
                    Config = new ThermalConstraintConfig { SensorId = "s", Role = _role, Target = 90, Critical = _role == SensorRole.CpuTemperature ? 98 : 102, UseModel = true },
                    Name = "s",
                    Temperature = temperature,
                    PowerW = power,
                },
            },
        };

        public void Run(int seconds, double power, bool dropPower = false)
        {
            for (var t = 0; t < seconds; t++)
            {
                Last = Controller.Compute(Input(Temperature, dropPower ? null : power));
                Duty = Math.Clamp(_shaper.Step(Last.Demand, 1, 15, 2.5, 10, Last.Emergency), _minDuty, 100);
                Temperature += (Ambient + _plantRise(power, Duty / 100) - Temperature) * (1 - Math.Exp(-1 / _tau));
                MaxTemperature = Math.Max(MaxTemperature, Temperature);
                MaxCorrection = Math.Max(MaxCorrection, Status.Correction);
            }
        }
    }

    [Fact]
    public void FeedforwardIsContinuousWhereTheFanStopsBeingEnough()
    {
        // 需要的轉速越過 100% 時要平滑地繼續增加：在邊界上跳一大步，功耗或修正量稍微變動，風扇就跟著大起大落
        foreach (var gamma in SteadyStateModel.Gammas)
        {
            var model = Learned(SensorRole.GpuHotSpotTemperature, gamma, 23.5 * (1 + gamma), 8).GetOrCreate("fan|s", SensorRole.GpuHotSpotTemperature);
            var previous = model.RequiredDuty(100, 0, 63)!.Value;
            for (var p = 100.0; p <= 900; p += 0.5)
            {
                var duty = model.RequiredDuty(p, 0, 63)!.Value;
                Assert.True(duty >= previous - 1e-9 && duty - previous <= 0.02, $"γ={gamma}、{p:0.0} W：{previous:0.000} → {duty:0.000}");
                previous = duty;
            }

            Assert.Equal(1.25, previous, 6);
        }
    }

    [Fact]
    public void CrossingTheFullSpeedBoundaryDoesNotDropTheFan()
    {
        // 樂觀的模型加上修正量，剛好在「全速也不夠」的邊界上：修正量慢慢減少時，舊版的需求一秒內掉 26%，溫度衝到 93–94°C
        var loop = new Loop(
            SensorRole.GpuHotSpotTemperature,
            Learned(SensorRole.GpuHotSpotTemperature, 1, 23.52, 8.35),
            (p, u) => Rise(66.2, 4, 7.6, p, u),
            tau: 60,
            minDuty: 30);
        loop.Run(120, 30);
        loop.Run(300, 350);
        loop.Run(300, 250);
        loop.Run(200, 350);
        loop.MaxTemperature = 0;
        loop.Run(1300, 350);
        Assert.True(loop.MaxTemperature <= 92, $"穩定負載中最高 {loop.MaxTemperature:0.0}°C（目標 90）");
    }

    [Theory]
    [InlineData(300, 240)]
    [InlineData(350, 250)]
    [InlineData(330, 200)]
    [InlineData(300, 150)]
    public void PowerStepDownWithAnAccurateModelIsNotAModelError(double high, double low)
    {
        // 功耗降低時，模型的穩態立刻變低，溫度要一兩分鐘才跟上；這段落差不是模型低估
        double Plant(double p, double u) => Rise(45, 2, 8, p, u);
        var loop = new Loop(SensorRole.GpuHotSpotTemperature, Learned(SensorRole.GpuHotSpotTemperature, 2, 45, 8), Plant, tau: 60, minDuty: 30);
        loop.Run(600, 100);
        for (var cycle = 0; cycle < 3; cycle++)
        {
            loop.Run(600, high);
            loop.Run(600, low);
        }

        Assert.True(loop.MaxCorrection < 1.5, $"模型準確，修正卻到 {loop.MaxCorrection:0.0}°C");
        Assert.True(loop.MaxTemperature <= 92, $"最高 {loop.MaxTemperature:0.0}°C");
    }

    [Fact]
    public void FirstPowerSampleAfterAStartIsNotEvidenceAgainstTheModel()
    {
        // 高負載中重新啟動：第一筆功耗剛好落在兩批推論之間
        var loop = new Loop(
            SensorRole.GpuHotSpotTemperature,
            Learned(SensorRole.GpuHotSpotTemperature, 2, 25, 8),
            (p, u) => Rise(25, 2, 8, p, u),
            tau: 60,
            minDuty: 30) { Temperature = 78 };
        loop.Run(1, 40);
        loop.Run(60, 330);
        Assert.True(loop.MaxCorrection < 1.5, $"模型準確，修正卻到 {loop.MaxCorrection:0.0}°C");
    }

    [Theory]
    [InlineData(20.0, 48, 45)] // 留下的是修正量
    [InlineData(16.0, 50, 48)] // 留下的是積分
    public void TheFanSlowsDownAgainWhenAHarderLoadIsOver(double extra, double before, double after)
    {
        // CPU 單一核心滿載時比模型熱十幾度，修正量或積分跟著升高；換成分散的負載後模型又準了。
        // 多出來的轉速讓溫度停在目標十幾度以下，舊版在這個範圍既不減少修正、也不往下積分，風扇就一直吵下去
        var hotter = extra;
        var loop = new Loop(
            SensorRole.CpuTemperature,
            Learned(SensorRole.CpuTemperature, 1, 124, 13),
            (p, u) => Rise(124, 1, 13, p, u) + hotter,
            tau: 30,
            minDuty: 0);
        loop.Run(900, before);
        hotter = 0;
        loop.MaxTemperature = 0;
        loop.Run(2400, after);
        Assert.True(loop.Duty <= 15, $"40 分鐘後風扇仍在 {loop.Duty:0}%（{loop.Temperature:0.0}°C、修正 {loop.Status.Correction:0.0}°C）；約 10% 就夠");
        Assert.True(loop.MaxTemperature <= 91.5, $"修正減少的過程最高 {loop.MaxTemperature:0.0}°C（目標 90）");
    }

    [Theory]
    [InlineData(SensorRole.GpuHotSpotTemperature)]
    [InlineData(SensorRole.GpuMemoryTemperature)]
    [InlineData(SensorRole.CpuTemperature)]
    public void ReadingsFromBeforeAPauseAreNotUsedAfterIt(SensorRole role)
    {
        // 風扇切到自動一陣子（或寫入失敗後暫停 60 秒），這段時間溫度升高了：
        // 恢復控制時不能把舊讀值和新讀值連成「一秒升 40 度」
        var loop = new Loop(role, new ModelStore(null), (_, _) => 0, tau: 1e9, minDuty: 30) { Temperature = 45 };
        for (var t = 0; t < 60; t++)
        {
            loop.Temperature = 45 + (t % 2 * 0.25);
            loop.Run(1, 40);
        }

        loop.Controller.Restart();
        for (var t = 0; t < 30; t++)
        {
            loop.Temperature = 82 + (t % 2 * 0.25);
            loop.Run(1, 200);
            Assert.False(loop.Last.Emergency, $"恢復後第 {t + 1} 秒誤判過熱（預測 {loop.Status.Predicted:0.0}°C，實際 82°C）");
        }

        Assert.True(loop.Status.Correction < 1.5, $"修正 {loop.Status.Correction:0.0}°C");
    }

    [Theory]
    [InlineData(SensorRole.GpuHotSpotTemperature, 1.0)]
    [InlineData(SensorRole.GpuHotSpotTemperature, 1.15)]
    [InlineData(SensorRole.GpuMemoryTemperature, 1.15)]
    public void PowerThatArrivesOneCycleLateDoesNotCancelTheFeedforward(SensorRole role, double scale)
    {
        // 高負載中開始控制，第一個週期還沒有功耗：積分只是「目前轉速」的猜測，不能拿來抵銷之後的前饋
        double Max(bool late)
        {
            var loop = new Loop(role, Learned(role, 2, 50, 8), (p, u) => Rise(50, 2, 8, p, u) * scale, tau: 60, minDuty: 30) { Temperature = 75 };
            loop.Run(1, 300, dropPower: late);
            loop.Run(900, 300);
            return loop.MaxTemperature;
        }

        var (onTime, delayed) = (Max(late: false), Max(late: true));
        Assert.True(delayed <= onTime + 0.7, $"最高 {onTime:0.0} → {delayed:0.0}°C");
    }

    [Fact]
    public void LosingThePowerReadingDoesNotMoveTheFan()
    {
        // 模型略偏保守，積分是負的：讀不到功耗時，舊版把前饋歸零並清掉積分，功耗回來後風扇突然加速
        var loop = new Loop(
            SensorRole.GpuHotSpotTemperature,
            Learned(SensorRole.GpuHotSpotTemperature, 2, 50, 8),
            (p, u) => Rise(42, 2, 8, p, u),
            tau: 60,
            minDuty: 30);
        loop.Run(1200, 300);
        var before = loop.Last.Demand;
        loop.Run(1, 300, dropPower: true);
        var during = loop.Last.Demand;
        loop.Run(5, 300);
        Assert.True(Math.Abs(during - before) < 3 && Math.Abs(loop.Last.Demand - before) < 3, $"需求 {before:0.0} → {during:0.0} → {loop.Last.Demand:0.0}%");
    }
}

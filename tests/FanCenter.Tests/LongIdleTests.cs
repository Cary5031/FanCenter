using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>
/// 長時間閒置不可以讓模型忘記高負載時學到的熱特性。實機（2026-12-23）：外接 RTX 3090 幾乎整天閒置，
/// 同一個高負載條件（330 W、轉速 60%）的熱點預測在兩次存檔之間從 82°C 變成 100°C，
/// 同一張卡兩個風扇的記憶體模型相差 32°C，信心度卻都是 100%。
/// </summary>
public class LongIdleTests
{
    /// <summary>「真實」的熱點：溫升 = (62·P/100 + 8·M)·g(u; γ=4) + 8。</summary>
    private static double HotSpotRise(double power, double load, double duty) =>
        (((62 * power / 100) + (8 * load)) * SteadyStateModel.G(duty, 4)) + 8;

    private static double Noise(Random random, double amplitude) => (random.NextDouble() - 0.5) * 2 * amplitude;

    private static void LearnUnderLoad(SteadyStateModel model, Random random, int samples)
    {
        for (var i = 0; i < samples; i++)
        {
            var p = 60 + (280 * random.NextDouble());
            var m = 0.1 + (0.8 * random.NextDouble());
            var u = 0.3 + (0.7 * random.NextDouble());
            model.Observe(p, m, u, HotSpotRise(p, m, u) + Noise(random, 0.3));
        }
    }

    /// <summary>閒置：功耗、轉速固定，只有感測器雜訊。每 12.5 秒一筆，10000 筆約一天半。</summary>
    private static void StayIdle(SteadyStateModel model, Random random, int samples)
    {
        for (var i = 0; i < samples; i++)
        {
            var p = 8 + Noise(random, 0.3);
            model.Observe(p, 0, 0.3, HotSpotRise(p, 0, 0.3) + Noise(random, 0.15));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void IdleDoesNotEraseWhatWasLearnedUnderLoad(int seed)
    {
        var random = new Random(seed);
        var model = new SteadyStateModel(SmartTuningTable.PriorFor(SensorRole.GpuHotSpotTemperature));
        LearnUnderLoad(model, random, 300);
        var gamma = model.Gamma;
        foreach (var idle in new[] { 100, 900, 9000 })
        {
            StayIdle(model, random, idle);
            Assert.Equal(gamma, model.Gamma);
            foreach (var (p, m, u) in new[] { (330.0, 0.9, 0.6), (330.0, 0.3, 0.9), (200.0, 0.5, 0.4) })
            {
                var error = model.PredictRise(p, m, u) - HotSpotRise(p, m, u);
                Assert.True(Math.Abs(error) <= 3, $"閒置 {idle} 筆後，{p:0} W、轉速 {u:0%} 的預測差 {error:+0.0;-0.0}°C（信心度 {model.Confidence:0.00}）");
            }
        }
    }

    [Fact]
    public void UnusedMemoryTermDoesNotFreezeTheOtherCoefficients()
    {
        // CPU 模型沒有記憶體負載（一律 0），這個係數永遠沒有資料。舊版它的共變異數一路累積到上限，
        // 上限的等比例縮小又抵銷了其他係數的遺忘：學了幾千筆之後功耗係數就再也學不動，
        // 實際的散熱特性一變，誤差全推給偏差項，偏差頂到 15°C、信心度只剩 15%（實機 2026-12-23）。
        // 真實特性取自 AI X1 Pro：晶粒熱阻加上隨轉速下降的鰭片熱阻
        static double Rise(double p, double u, double die) => 8 + (p * (die + (1 / (3.35 * Math.Pow(u, 0.8)))));
        var random = new Random(5);
        var model = new SteadyStateModel(SmartTuningTable.PriorFor(SensorRole.CpuTemperature));
        void Run(int samples, double die)
        {
            for (var i = 0; i < samples; i++)
            {
                var p = 6 + (52 * random.NextDouble());
                var u = 0.22 + (0.19 * random.NextDouble());
                model.Observe(p, 0, u, Rise(p, u, die) + Noise(random, 0.5));
            }
        }

        // 熱源換地方（內顯跑 LLM → CPU 核心滿載）：同樣的功耗，核心更熱
        Run(6000, die: 0.10);
        Run(1200, die: 0.40);
        foreach (var (p, u) in new[] { (55.0, 0.36), (55.0, 0.41), (30.0, 0.32), (7.0, 0.22) })
        {
            var error = model.PredictRise(p, 0, u) - Rise(p, u, 0.40);
            Assert.True(Math.Abs(error) <= 3, $"{p:0} W、轉速 {u:0%} 的預測差 {error:+0.0;-0.0}°C（θP {model.Theta[0]:0}、偏差 {model.Theta[2]:0.0}）");
        }
    }

    /// <summary>
    /// 閉迴路：外接卡先在各種負載下學習，閒置約 12 小時（直接把閒置樣本餵給模型，省下模擬時間），再突然跑 LLM。
    /// 舊版的模型這時已經忘記高負載，預測只有三、四十度，風扇不提早加速，熱點衝到 97°C。
    /// </summary>
    [Fact]
    public void FirstLoadAfterALongIdleStillHoldsTheTarget()
    {
        static GpuThermalPlant Plant() => new() { IdlePower = 5, MemPowerBase = 3, G0 = 0.5, G1 = 12, DieResistance = 0.03, HotSpotResistance = 0.1 };
        static void Configure(AppConfig config, HardwareRegistry registry)
        {
            ConfigFactory.EnableSmart(config, registry, AcousticProfile.Performance, includePower: true);
            foreach (var fan in registry.Fans.Where(f => f.Device.Kind == DeviceKind.Gpu))
            {
                foreach (var c in config.Fans[fan.Id].Smart.Constraints)
                {
                    ConfigFactory.SetTarget(c, c.Role == SensorRole.GpuCoreTemperature ? 89 : 90, AcousticProfile.Performance);
                }
            }
        }

        var training = new List<WorkloadPhase>();
        foreach (var (core, memory) in new[] { (0.25, 0.10), (0.45, 0.20), (0.62, 0.25), (0.78, 0.30), (0.95, 0.35), (0.55, 0.60) })
        {
            training.Add(new(700, "學習", core, memory, 0.10));
            training.Add(new(500, "學習", 0, 0, 0.06));
        }

        var models = new ModelStore(null);
        var learn = new WorkloadScript(training);
        SimulationBench.Run("學習", Configure, learn.TotalSeconds - 1, models: models, provider: new SimulatedProvider(learn, gpu: Plant()));

        // 閒置：以模型自己在閒置點的預測當真實值（模型在閒置點是準的），加上感測器雜訊
        var random = new Random(11);
        foreach (var fan in new[] { "1", "2" })
        {
            foreach (var (sensor, role, noise) in new[]
                     {
                         (SimulationBench.HotSpot, SensorRole.GpuHotSpotTemperature, 0.15),
                         (SimulationBench.Core, SensorRole.GpuCoreTemperature, 0.3),
                         (SimulationBench.Memory, SensorRole.GpuMemoryTemperature, 0.3),
                     })
            {
                var model = models.GetOrCreate($"{SimulationBench.GpuId}/fan/{fan}|{sensor}", role);
                Assert.True(model.Samples > 20, $"{sensor} 學習樣本 {model.Samples}");
                var rise = model.PredictRise(8, 0, 0.3);
                for (var i = 0; i < 3500; i++)
                {
                    model.Observe(8 + Noise(random, 0.4), 0, 0.3, rise + Noise(random, noise));
                }
            }
        }

        var bursts = new List<WorkloadPhase> { new(60, "閒置", 0, 0, 0.06) };
        for (var t = 0.0; t < 900;)
        {
            var high = random.Next(3, 9);
            var low = random.Next(3, 9);
            bursts.Add(new(high, "LLM", 0.78, 0.30, 0.12));
            bursts.Add(new(low, "LLM", 0.55, 0.25, 0.10));
            t += high + low;
        }

        var load = new WorkloadScript(bursts);
        var run = SimulationBench.Run("LLM", Configure, load.TotalSeconds - 1, models: models, provider: new SimulatedProvider(load, gpu: Plant()));
        var max = run.Max(SimulationBench.HotSpot, "LLM");
        var over = run.SecondsAbove(SimulationBench.HotSpot, 92, "LLM");
        Assert.True(max <= 93 && over <= 10, $"熱點最高 {max:0.0}°C（目標 90），超過 92°C {over:0} 秒");
    }
}

public class DamagedModelFileTests
{
    [Theory]
    [InlineData("{\"fan|cpu\":null}")]
    [InlineData("{\"fan|cpu\":{\"Samples\":500,\"Candidates\":null}}")]
    [InlineData("{\"fan|cpu\":{\"Samples\":500,\"Candidates\":[null]}}")]
    [InlineData("{\"fan|cpu\":{\"Samples\":500,\"Candidates\":[{\"Gamma\":1,\"Mse\":1,\"Theta\":null,\"Covariance\":null}]}}")]
    [InlineData("{\"fan|cpu\":{\"Samples\":500,\"Candidates\":[{\"Gamma\":1,\"Mse\":1,\"Theta\":[90,0,5],\"Covariance\":null}]}}")]
    public void ADamagedEntryStartsOverInsteadOfFailingEveryCycle(string json)
    {
        // 舊版在這裡丟出例外：該風扇每個週期都失敗、交還硬體，直到使用者刪掉檔案
        var path = Path.Combine(Path.GetTempPath(), "fancenter-damaged-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, json);
            var model = new ModelStore(path).GetOrCreate("fan|cpu", SensorRole.CpuTemperature);
            Assert.Equal(0, model.Samples);
            Assert.True(model.PredictRise(30, 0, 0.4) > 0);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>
/// 信心度低只代表「學到的模型誤差大」，不代表內建的物理先驗比較準。實機（2026-12-23，AI X1 Pro）：
/// 同樣約 30 W，負載分散時 CPU 約 67°C、集中在單一核心時約 83°C，模型的誤差因此到 7–8°C、信心度變成 0；
/// 舊版改採先驗，但先驗在同一批資料上的誤差是 29°C，連模型修正的上限（25°C）都補不回來。
/// </summary>
public class PriorFallbackTests
{
    private const double Ambient = 26;

    private static double CpuRise(double p, double u) => 8 + (p * (0.35 + (1 / (3.35 * Math.Pow(u, 0.8)))));

    /// <summary>30 W、轉速 36%、溫度離目標還遠（修正不會介入）時，控制器採用的穩態預測（溫升）。</summary>
    private static double SteadyRise(ModelStore models)
    {
        var controller = new SmartFanController("fan", models);
        SmartOutput? output = null;
        for (var t = 0; t < 15; t++)
        {
            output = controller.Compute(new SmartInput
            {
                Dt = 1,
                AppliedDuty = 36,
                Ambient = Ambient,
                Learning = false,
                Constraints = new[]
                {
                    new ConstraintInput
                    {
                        Config = new ThermalConstraintConfig { SensorId = "cpu", Role = SensorRole.CpuTemperature, Target = 90, Critical = 98, UseModel = true },
                        Name = "CPU",
                        Temperature = 60,
                        PowerW = 30,
                    },
                },
            });
        }

        var status = output!.Constraints.Single();
        Assert.Equal(0, status.Correction);
        return status.SteadyState!.Value - Ambient;
    }

    [Fact]
    public void ScatteredDataDoNotMakeTheControllerTrustAWorsePrior()
    {
        var models = new ModelStore(null);
        var model = models.GetOrCreate("fan|cpu", SensorRole.CpuTemperature);
        var random = new Random(4);
        for (var i = 0; i < 400; i++)
        {
            var p = 8 + (47 * random.NextDouble());
            var u = 0.22 + (0.19 * random.NextDouble());
            model.Observe(p, 0, u, CpuRise(p, u) + (random.Next(2) == 0 ? 7 : -7));
        }

        Assert.True(model.Confidence < 0.2, $"信心度 {model.Confidence:0.00}（誤差 {model.RmsError:0.0}°C）");
        var error = SteadyRise(models) - CpuRise(30, 0.36);
        Assert.True(Math.Abs(error) <= 5, $"穩態預測差 {error:+0.0;-0.0}°C");
    }

    [Fact]
    public void ModelThatIsWorseThanThePriorIsStillIgnored()
    {
        // 真實系統剛好等於先驗，讀進來的模型卻嚴重高估、而且很固執（共變異數很小）
        var path = Path.Combine(Path.GetTempPath(), "fancenter-bad-model-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, SteadyStateModelState>
            {
                ["fan|cpu"] = new()
                {
                    Samples = 5000,
                    MinPower = 5,
                    MaxPower = 58,
                    MinDuty = 0.2,
                    MaxDuty = 0.5,
                    Candidates =
                    {
                        new SteadyStateModelState.CandidateState
                        {
                            Gamma = 1, Mse = 60, Updates = 5000, Theta = new double[] { 260, 0, 15 },
                            Covariance = new[] { 1e-4, 0, 0, 0, 1e-4, 0, 0, 0, 1e-4 },
                        },
                    },
                },
            }));
            var models = new ModelStore(path);
            var model = models.GetOrCreate("fan|cpu", SensorRole.CpuTemperature);
            var prior = new SteadyStateModel(SmartTuningTable.PriorFor(SensorRole.CpuTemperature));
            for (var i = 0; i < 12; i++)
            {
                model.Observe(20 + (2 * i), 0, 0.36, prior.PredictRise(20 + (2 * i), 0, 0.36));
            }

            var error = SteadyRise(models) - prior.PredictRise(30, 0, 0.36);
            Assert.True(Math.Abs(error) <= 3, $"穩態預測差 {error:+0.0;-0.0}°C（模型誤差 {model.RmsError:0.0}°C）");
        }
        finally
        {
            File.Delete(path);
        }
    }
}

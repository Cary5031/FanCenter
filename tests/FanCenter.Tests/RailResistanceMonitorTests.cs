using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.Nvidia;
using FanCenter.Core.Model;
using Xunit;

namespace FanCenter.Tests;

/// <summary>
/// 接頭電阻監測：用模擬的電源與線材產生各路電壓、電流（含電源壓降、電壓漂移、量測雜訊、負載分配變化），
/// 驗證學習、比對、分級與存檔。模擬參數參考 RTX 3090 FE 的實測：閒置約 100 W、各路電壓雜訊約 1.5 mV。
/// </summary>
public class RailResistanceMonitorTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>PCIe 插槽（66 W）＋兩個 8-pin（150 W），和 RTX 3090 FE 相同。</summary>
    private static readonly RailSpec[] ThreeRails =
    [
        new("PCIe 插槽", 66 / 12.0, false),
        new("8-pin #1", 150 / 12.0, true),
        new("8-pin #2", 150 / 12.0, true),
    ];

    /// <summary>模擬的電源與線材：V_j = U0 − 電源壓降 × 總電流 + 漂移 + c_j − R_j × I_j + 雜訊。</summary>
    private sealed class Rig
    {
        private readonly Random _rng;

        public Rig(int seed = 1, int rails = 3)
        {
            _rng = new Random(seed);
            R = rails == 3 ? [0.012, 0.007, 0.008] : [0.012, 0.003];
            C = rails == 3 ? [0.010, -0.005, -0.012] : [0.006, -0.006];
        }

        public double[] R { get; }

        public double[] C { get; }

        public double U0 { get; set; } = 12.30;

        public double Droop { get; set; } = 0.003;

        public double Drift { get; set; }

        public double Noise { get; set; } = 0.0015;

        /// <summary>8-pin #1 分到的比例（兩個 8-pin 合計為 1）的範圍中心與半寬。</summary>
        public (double Center, double Spread) Split { get; set; } = (0.49, 0.02);

        public (double?[] Volts, double?[] Amps) Sample(double boardWatts)
        {
            var total = boardWatts / 12.2;
            var slot = Math.Min(total * Uniform(0.15, 0.03), 5.4);
            double[] amps;
            if (R.Length == 3)
            {
                var split = Uniform(Split.Center, Split.Spread);
                amps = [slot, (total - slot) * split, (total - slot) * (1 - split)];
            }
            else
            {
                amps = [slot, total - slot];
            }

            var u = U0 - (Droop * total) + Drift;
            var volts = new double?[amps.Length];
            for (var j = 0; j < amps.Length; j++)
            {
                volts[j] = u + C[j] - (R[j] * amps[j]) + (Noise * Gaussian());
            }

            return (volts, amps.Select(a => (double?)a).ToArray());
        }

        public double Uniform(double center, double halfWidth) => center + ((_rng.NextDouble() * 2) - 1) * halfWidth;

        private double Gaussian() => Math.Sqrt(-2 * Math.Log(1 - _rng.NextDouble())) * Math.Cos(2 * Math.PI * _rng.NextDouble());
    }

    private static List<RailMonitorEvent> Feed(RailResistanceMonitor monitor, Rig rig, int count, Func<int, double> watts, ref DateTime now)
    {
        var events = new List<RailMonitorEvent>();
        for (var i = 0; i < count; i++)
        {
            var (v, a) = rig.Sample(watts(i));
            events.AddRange(monitor.Add(v, a, now));
            now = now.AddSeconds(1);
        }

        return events;
    }

    /// <summary>閒置與高負載交替（各 3 分鐘），直到學會。</summary>
    private static RailResistanceMonitor Learned(Rig rig, RailSpec[] rails, ref DateTime now, double loadWatts = 320)
    {
        var monitor = new RailResistanceMonitor(rails);
        for (var round = 0; round < 10 && !monitor.Learned; round++)
        {
            Feed(monitor, rig, 180, _ => rig.Uniform(100, 10), ref now);
            Feed(monitor, rig, 180, _ => rig.Uniform(loadWatts, 30), ref now);
        }

        Assert.True(monitor.Learned);
        return monitor;
    }

    [Fact]
    public void IdleDataAloneDoesNotLearn()
    {
        var rig = new Rig();
        var monitor = new RailResistanceMonitor(ThreeRails);
        var now = T0;
        var events = Feed(monitor, rig, 1200, _ => rig.Uniform(100, 10), ref now);

        Assert.False(monitor.Learned);
        Assert.Empty(events);
        Assert.InRange(monitor.LearningProgress, 0.49, 0.51);
        Assert.Null(monitor.DeltaMilliohms(1));
        Assert.Equal(RailHealth.Unknown, monitor.Health(1));
    }

    [Fact]
    public void LearnsOnceIdleAndLoadDataAreEnough()
    {
        var rig = new Rig();
        var monitor = new RailResistanceMonitor(ThreeRails);
        var now = T0;
        var events = Feed(monitor, rig, 400, _ => rig.Uniform(100, 10), ref now);
        events.AddRange(Feed(monitor, rig, 400, _ => rig.Uniform(320, 30), ref now));

        var learned = Assert.Single(events.OfType<BaselineLearned>());
        Assert.True(monitor.Learned);
        Assert.Equal(1.0, monitor.LearningProgress);
        Assert.InRange(learned.RmsMillivolts, 1.0, 2.5);
        Assert.NotNull(monitor.State.LearnedUtc);
    }

    [Fact]
    public void HealthyRailsStayNormalWhenLoadMixAndSupplyChange()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        // 學會之後：負載分配變得更不平均、電源壓降變大、電壓緩慢漂移
        rig.Split = (0.50, 0.06);
        rig.Droop = 0.005;
        var events = new List<RailMonitorEvent>();
        for (var i = 0; i < 900; i++)
        {
            rig.Drift = 0.03 * Math.Sin(i / 60.0);
            events.AddRange(Feed(monitor, rig, 1, _ => rig.Uniform(300, 60), ref now));
        }

        Assert.DoesNotContain(events, e => e is HealthChanged { To: >= RailHealth.Warning });
        Assert.Equal(RailHealth.Normal, monitor.Health(1));
        Assert.Equal(RailHealth.Normal, monitor.Health(2));
        Assert.InRange(monitor.DeltaMilliohms(1)!.Value, -0.7, 0.7);
        Assert.InRange(monitor.DeltaMilliohms(2)!.Value, -0.7, 0.7);
    }

    [Fact]
    public void DetectsModerateIncreaseOnOneRailAsWarning()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        rig.R[1] += 0.005;
        var events = Feed(monitor, rig, 150, _ => rig.Uniform(320, 30), ref now);

        Assert.Equal(RailHealth.Warning, monitor.Health(1));
        Assert.InRange(monitor.DeltaMilliohms(1)!.Value, 4.5, 5.5);
        Assert.InRange(monitor.HeatWatts(1)!.Value, 0.7, 0.86);
        Assert.Equal(RailHealth.Normal, monitor.Health(2));
        Assert.InRange(monitor.DeltaMilliohms(2)!.Value, -0.7, 0.7);
        var change = Assert.Single(events.OfType<HealthChanged>(), e => e.Rail == 1);
        Assert.Equal(RailHealth.Warning, change.To);
    }

    [Fact]
    public void LargeIncreaseIsCritical()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        rig.R[2] += 0.012;
        Feed(monitor, rig, 150, _ => rig.Uniform(320, 30), ref now);

        Assert.Equal(RailHealth.Critical, monitor.Health(2));
        Assert.InRange(monitor.DeltaMilliohms(2)!.Value, 11, 13);
        Assert.Equal(RailHealth.Normal, monitor.Health(1));
        Assert.InRange(monitor.DeltaMilliohms(1)!.Value, -0.7, 0.7);
    }

    [Fact]
    public void BothCablesWorseAreBothDetected()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        // 例如顯示卡端的 12-pin 沒插緊：兩路一起變差，以 PCIe 插槽為參考
        rig.R[1] += 0.005;
        rig.R[2] += 0.005;
        Feed(monitor, rig, 150, _ => rig.Uniform(320, 30), ref now);

        Assert.Equal(RailHealth.Warning, monitor.Health(1));
        Assert.Equal(RailHealth.Warning, monitor.Health(2));
        Assert.InRange(monitor.DeltaMilliohms(1)!.Value, 4.5, 5.5);
        Assert.InRange(monitor.DeltaMilliohms(2)!.Value, 4.5, 5.5);
    }

    [Fact]
    public void SlotOrSupplyChangesDoNotAccuseCableRails()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        // PCIe 插槽那一路變差、電源電壓整體掉 150 mV：都不是 8-pin 的問題
        rig.R[0] += 0.020;
        rig.U0 -= 0.150;
        var events = Feed(monitor, rig, 300, _ => rig.Uniform(320, 30), ref now);

        Assert.DoesNotContain(events, e => e is HealthChanged { To: >= RailHealth.Warning });
        Assert.InRange(monitor.DeltaMilliohms(1)!.Value, -0.7, 0.7);
        Assert.InRange(monitor.DeltaMilliohms(2)!.Value, -0.7, 0.7);
    }

    [Fact]
    public void ShortGlitchesDoNotTrigger()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        for (var i = 0; i < 120; i++)
        {
            var (v, a) = rig.Sample(rig.Uniform(320, 30));
            if (i % 12 == 0)
            {
                v[1] -= 0.5; // 偶發的突波（例如功耗與電流的取樣時間沒對齊）
            }

            monitor.Add(v, a, now);
            now = now.AddSeconds(1);
        }

        Assert.Equal(RailHealth.Normal, monitor.Health(1));
        Assert.InRange(monitor.DeltaMilliohms(1)!.Value, -1, 1);
    }

    [Fact]
    public void IdleSamplesAfterLearningDoNotCount()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        // 接頭變差，但之後一直閒置：電流太小，不判斷
        var fresh = new RailResistanceMonitor(ThreeRails, monitor.State);
        rig.R[1] += 0.020;
        Feed(fresh, rig, 600, _ => rig.Uniform(100, 10), ref now);

        Assert.Equal(RailHealth.Unknown, fresh.Health(1));
        Assert.Null(fresh.DeltaMilliohms(1));
    }

    [Fact]
    public void ReportsEachLoadSession()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);
        Feed(monitor, rig, 130, _ => rig.Uniform(100, 10), ref now); // 結束學習時開始的那一段

        var events = Feed(monitor, rig, 200, _ => rig.Uniform(320, 30), ref now);
        events.AddRange(Feed(monitor, rig, 130, _ => rig.Uniform(100, 10), ref now));

        var session = Assert.Single(events.OfType<LoadSessionEnded>());
        Assert.InRange(session.Duration.TotalSeconds, 190, 200);
        Assert.Equal(new[] { 1, 2 }, session.Deltas.Select(d => d.Rail));
        Assert.All(session.Deltas, d => Assert.InRange(d.DeltaMilliohms!.Value, -0.7, 0.7));
    }

    [Fact]
    public void LongLoadIsSummarizedEverySixHours()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);
        Feed(monitor, rig, 130, _ => rig.Uniform(100, 10), ref now);

        var events = Feed(monitor, rig, (int)RailResistanceMonitor.MaxSession.TotalSeconds + 600, _ => rig.Uniform(320, 30), ref now);

        var session = Assert.Single(events.OfType<LoadSessionEnded>());
        Assert.Equal(RailResistanceMonitor.MaxSession, session.Duration);
    }

    [Fact]
    public void BaselineIsRejectedWhenTheModelDoesNotFit()
    {
        var rig = new Rig { Noise = 0.03 };
        var monitor = new RailResistanceMonitor(ThreeRails);
        var now = T0;
        var events = Feed(monitor, rig, 400, _ => rig.Uniform(100, 10), ref now);
        events.AddRange(Feed(monitor, rig, 400, _ => rig.Uniform(320, 30), ref now));

        Assert.NotEmpty(events.OfType<BaselineRejected>());
        Assert.False(monitor.Learned);
        Assert.Equal(0.99, monitor.LearningProgress);
        Assert.True(monitor.State.NextSolveAt > monitor.State.Samples);
    }

    [Fact]
    public void TwoRailCardWith16PinIsMonitored()
    {
        RailSpec[] rails = [new("PCIe 插槽", 66 / 12.0, false), new("16-pin", 450 / 12.0, true)];
        var rig = new Rig(seed: 7, rails: 2);
        var now = T0;
        var monitor = Learned(rig, rails, ref now, loadWatts: 420);

        Feed(monitor, rig, 150, _ => rig.Uniform(420, 30), ref now);
        Assert.Equal(RailHealth.Normal, monitor.Health(1));

        // 16-pin 電流大，電阻多 1.5 mΩ 在額定 37.5 A 時就多發熱約 2.1 W
        rig.R[1] += 0.0015;
        Feed(monitor, rig, 150, _ => rig.Uniform(420, 30), ref now);
        Assert.Equal(RailHealth.Critical, monitor.Health(1));
        Assert.InRange(monitor.DeltaMilliohms(1)!.Value, 1.2, 1.8);
    }

    [Fact]
    public void ResetStartsLearningAgain()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);
        rig.R[1] += 0.012;
        Feed(monitor, rig, 150, _ => rig.Uniform(320, 30), ref now);
        Assert.Equal(RailHealth.Critical, monitor.Health(1));

        monitor.Reset();

        Assert.False(monitor.Learned);
        Assert.Equal(0, monitor.State.Samples);
        Assert.Equal(RailHealth.Unknown, monitor.Health(1));
        Assert.Null(monitor.DeltaMilliohms(1));
        Assert.True(monitor.Dirty);
    }

    [Theory]
    [InlineData(0.30, 0.030, "Normal", "Normal")]
    [InlineData(0.50, 0.030, "Normal", "Warning")]
    [InlineData(0.50, 0.010, "Normal", "Normal")] // 壓降太小（雜訊範圍），不判斷
    [InlineData(0.45, 0.030, "Warning", "Warning")] // 還在門檻的 80% 以上，維持
    [InlineData(0.39, 0.030, "Warning", "Normal")]
    [InlineData(1.50, 0.100, "Normal", "Critical")]
    [InlineData(1.30, 0.100, "Critical", "Critical")]
    [InlineData(1.10, 0.100, "Critical", "Warning")]
    public void ClassifyUsesHeatDropAndHysteresis(double heat, double drop, string current, string expected) =>
        Assert.Equal(Enum.Parse<RailHealth>(expected), RailResistanceMonitor.Classify(heat, drop, Enum.Parse<RailHealth>(current)));

    [Fact]
    public void StoredStateResumesAndIncompatibleStateStartsFresh()
    {
        var rig = new Rig();
        var now = T0;
        var partial = new RailResistanceMonitor(ThreeRails);
        Feed(partial, rig, 300, _ => rig.Uniform(100, 10), ref now);

        var path = Path.Combine(Path.GetTempPath(), $"fancenter-rails-{Guid.NewGuid():N}.json");
        try
        {
            var store = new RailBaselineStore(path);
            var key = RailBaselineStore.KeyFor("GPU-test-uuid");
            store.Put(key, partial.State);
            store.Save();

            var reloaded = new RailBaselineStore(path).Get(key);
            var resumed = new RailResistanceMonitor(ThreeRails, reloaded);
            Assert.Equal(300, resumed.State.Samples);
            Assert.Equal(partial.State.Ata, resumed.State.Ata);

            RailSpec[] other = [ThreeRails[0], ThreeRails[1], new("16-pin", 450 / 12.0, true)];
            var fresh = new RailResistanceMonitor(other, reloaded);
            Assert.Equal(0, fresh.State.Samples);

            store.Clear();
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadOnlyStoreNeverWrites()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fancenter-rails-{Guid.NewGuid():N}.json");
        try
        {
            var store = new RailBaselineStore(path);
            store.Put("gpu-a", new RailMonitorState { Samples = 5 });
            store.Save();
            var before = File.ReadAllText(path);

            // 命令列工具：讀得到常駐版學到的基準，但不寫入、不刪除
            var readOnly = new RailBaselineStore(path, readOnly: true);
            Assert.False(readOnly.CanSave);
            Assert.Equal(5, readOnly.Get("gpu-a")!.Samples);
            readOnly.Put("gpu-a", new RailMonitorState { Samples = 9 });
            readOnly.Save();
            readOnly.Clear();
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LearnedBaselineSurvivesRestart()
    {
        var rig = new Rig();
        var now = T0;
        var monitor = Learned(rig, ThreeRails, ref now);

        var restarted = new RailResistanceMonitor(ThreeRails, monitor.State);
        Assert.True(restarted.Learned);
        rig.R[1] += 0.005;
        Feed(restarted, rig, 150, _ => rig.Uniform(320, 30), ref now);
        Assert.Equal(RailHealth.Warning, restarted.Health(1));
    }

    [Fact]
    public void KeyHidesTheGpuIdentity()
    {
        var key = RailBaselineStore.KeyFor("GPU-12345678-aaaa-bbbb-cccc-1234567890ab");
        Assert.StartsWith("gpu-", key);
        Assert.Equal(20, key.Length);
        Assert.DoesNotContain("12345678", key);
        Assert.Equal(key, RailBaselineStore.KeyFor("GPU-12345678-aaaa-bbbb-cccc-1234567890ab"));
    }

    [Fact]
    public void SolveSymmetricMatchesKnownSolution()
    {
        var a = new double[,] { { 4, 1, 2 }, { 1, 3, 0 }, { 2, 0, 5 } };
        double[] expected = [1, -2, 3];
        var b = new double[3];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                b[i] += a[i, j] * expected[j];
            }
        }

        var x = RailResistanceMonitor.SolveSymmetric(a, b)!;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(expected[i], x[i], 9);
        }

        Assert.Null(RailResistanceMonitor.SolveSymmetric(new double[,] { { 1, 2 }, { 2, 1 } }, [1, 1]));
    }

    [Fact]
    public void InvalidSamplesAreIgnored()
    {
        var monitor = new RailResistanceMonitor(ThreeRails);
        monitor.Add([12.2, 12.2, null], [1.5, 3.4, 3.5], T0);
        monitor.Add([12.2, 12.2, 12.2], [1.5, 3.4, 0.1], T0);
        monitor.Add([12.2, 9.0, 12.2], [1.5, 3.4, 3.5], T0);
        monitor.Add([12.2, 12.2, double.NaN], [1.5, 3.4, 3.5], T0);
        Assert.Equal(0, monitor.State.Samples);

        monitor.Add([12.27, 12.26, 12.25], [1.5, 3.4, 3.5], T0);
        Assert.Equal(1, monitor.State.Samples);
    }

    [Fact]
    public void RailAlertNamesTheRailAndAsksForAction()
    {
        var device = new Device("gpu:nvidia-geforce-rtx-3090#0", "NVIDIA GeForce RTX 3090", DeviceKind.Gpu);
        var warning = NvmlProvider.RailAlert(device, ThreeRails[1], RailHealth.Warning, 4.1, 0.64);
        Assert.Equal(AlertSeverity.Warning, warning.Severity);
        Assert.True(warning.Notify);
        Assert.Equal("rail-resistance:gpu:nvidia-geforce-rtx-3090#0/8-pin #1", warning.Key);
        Assert.Contains("8-pin #1", warning.Message);
        Assert.Contains("4.1 mΩ", warning.Message);
        Assert.Contains("12.5 A", warning.Message);
        Assert.Contains("重設電阻基準", warning.Message);

        var critical = NvmlProvider.RailAlert(device, ThreeRails[1], RailHealth.Critical, 11, 1.7);
        Assert.Equal(AlertSeverity.Critical, critical.Severity);
        Assert.Contains("停止高負載", critical.Message);
    }

    [Theory]
    [InlineData(66, true, 5.5)]
    [InlineData(150, false, 12.5)]
    [InlineData(450, false, 37.5)]
    public void PowerRailKnowsSlotAndRatedCurrent(double defaultWatts, bool isSlot, double ratedAmps)
    {
        var rail = new PowerRail("x", 4, 5, 8, defaultWatts);
        Assert.Equal(isSlot, rail.IsSlot);
        Assert.Equal(ratedAmps, rail.RatedAmps, 6);
    }
}

using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fancenter-engine-" + Guid.NewGuid().ToString("N"));

    public EngineTests() => Directory.CreateDirectory(_dir);

    private string JournalPath => Path.Combine(_dir, "recovery.json");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static (SimulatedProvider Sim, HardwareHub Hub) CreateHub()
    {
        var sim = new SimulatedProvider();
        return (sim, new HardwareHub(new IHardwareProvider[] { sim }, NullLog.Instance));
    }

    private static FanState Fan(EngineSnapshot snapshot) => snapshot.Fans.First(f => f.FanId == SimulationBench.GpuFan);

    [Fact]
    public void ManualModeTakesControlAndAutoReleasesIt()
    {
        var (_, hub) = CreateHub();
        using (hub)
        {
            var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(JournalPath), NullLog.Instance);
            engine.Initialize();
            engine.UpdateConfig((c, _) =>
            {
                c.Fans[SimulationBench.GpuFan].Mode = FanControlMode.Manual;
                c.Fans[SimulationBench.GpuFan].ManualPercent = 65;
            });

            var t0 = DateTime.UtcNow;
            EngineSnapshot? s = null;
            for (var t = 1; t <= 3; t++)
            {
                s = engine.Step(t0.AddSeconds(t));
            }

            Assert.True(Fan(s!).Controlled);
            Assert.Equal(65, Fan(s!).CommandedPercent);
            Assert.True(File.Exists(JournalPath), "取得控制權前應先寫入還原記錄");
            Assert.Contains(SimulationBench.GpuFan, File.ReadAllText(JournalPath));

            engine.UpdateConfig((c, _) => c.Fans[SimulationBench.GpuFan].Mode = FanControlMode.Auto);
            s = engine.Step(t0.AddSeconds(4));
            Assert.False(Fan(s!).Controlled);

            engine.Shutdown();
            Assert.False(File.Exists(JournalPath), "正常結束應清除還原記錄");
        }
    }

    [Fact]
    public void CrashedSessionIsRecoveredOnNextStart()
    {
        // 第一次執行：取得控制權後「當掉」（沒有呼叫 Shutdown）
        var (_, hub1) = CreateHub();
        using (hub1)
        {
            var engine = new ControlEngine(hub1, new AppConfig(), new ModelStore(null), new RecoveryJournal(JournalPath), NullLog.Instance);
            engine.Initialize();
            engine.UpdateConfig((c, _) => c.Fans[SimulationBench.GpuFan].Mode = FanControlMode.Manual);
            engine.Step(DateTime.UtcNow.AddSeconds(1));
        }

        var journal = new RecoveryJournal(JournalPath);
        Assert.NotNull(journal.Previous);
        Assert.Contains(SimulationBench.GpuFan, journal.Previous!.OwnedFans);

        // 第二次執行：啟動時依記錄交還風扇，並清除記錄
        var (_, hub2) = CreateHub();
        using (hub2)
        {
            var engine = new ControlEngine(hub2, new AppConfig(), new ModelStore(null), journal, NullLog.Instance);
            engine.Initialize();
            Assert.Null(journal.Previous);
            Assert.False(File.Exists(JournalPath));
            engine.Shutdown();
        }
    }

    [Fact]
    public void HardLimitOverridesManualMode()
    {
        // 使用者手動把風扇固定在 30%，卻跑記憶體密集的 AI 負載：溫度到硬體極限時必須強制全速
        var (sim, hub) = CreateHub();
        using (hub)
        {
            sim.OverridePhase = WorkloadScript.Demo.Phases.First(p => p.Name.StartsWith("AI", StringComparison.Ordinal));
            var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
            engine.Initialize();
            engine.UpdateConfig((c, _) =>
            {
                c.Fans[SimulationBench.GpuFan].Mode = FanControlMode.Manual;
                c.Fans[SimulationBench.GpuFan].ManualPercent = 30;
            });

            var t0 = DateTime.UtcNow;
            var emergency = false;
            double maxMemory = 0;
            for (var t = 1; t <= 900; t++)
            {
                var s = engine.Step(t0.AddSeconds(t))!;
                maxMemory = Math.Max(maxMemory, s.Value(SimulationBench.Memory) ?? 0);
                if (Fan(s).Emergency)
                {
                    emergency = true;
                    Assert.Equal(100, Fan(s).CommandedPercent);
                }
            }

            engine.Shutdown();
            Assert.True(emergency, $"記憶體最高 {maxMemory:0}°C，卻沒有觸發極限保護");
            Assert.True(maxMemory <= SmartTuningTable.HardLimit(SensorRole.GpuMemoryTemperature) + 4, $"記憶體最高 {maxMemory:0}°C");
        }
    }

    [Fact]
    public void ChassisFansFollowSystemHeat()
    {
        var (sim, hub) = CreateHub();
        using (hub)
        {
            var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
            engine.Initialize();
            engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
            var t0 = DateTime.UtcNow;
            var t = 0;

            double Settle(WorkloadPhase phase)
            {
                sim.OverridePhase = phase;
                var duties = new List<double>();
                for (var i = 0; i < 300; i++)
                {
                    var s = engine.Step(t0.AddSeconds(++t))!;
                    if (i >= 270)
                    {
                        duties.Add(s.Value(SimulationBench.CaseFanDuty) ?? double.NaN);
                    }
                }

                return duties.Average();
            }

            var idle = Settle(WorkloadScript.Demo.Phases[0]);
            var gaming = Settle(WorkloadScript.Demo.Phases[1]);
            engine.Shutdown();
            Assert.True(idle <= 25, $"閒置時機殼風扇 {idle:0}%");
            Assert.True(gaming >= 40, $"遊戲時機殼風扇 {gaming:0}%（系統約 380 W）");
        }
    }

    [Fact]
    public void SensorsUsedByControlAreMarked()
    {
        // 螢幕關閉時只有「控溫用不到」的元件可以降低讀取頻率
        var (_, hub) = CreateHub();
        using (hub)
        {
            var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
            engine.Initialize();
            var all = hub.Registry.Devices.SelectMany(d => d.Sensors).ToList();
            bool Used(string id) => all.First(s => s.Id == id).UsedByControl;
            var t0 = DateTime.UtcNow;
            engine.Step(t0.AddSeconds(1));
            Assert.DoesNotContain(all, s => s.UsedByControl);

            engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
            engine.Step(t0.AddSeconds(2));
            Assert.True(Used(SimulationBench.Memory), "GPU 記憶體溫度是 GPU 風扇的條件");
            Assert.True(Used(SimulationBench.GpuFanRpm), "受控風扇的轉速");
            Assert.True(Used(SimulationBench.CpuTemp), "CPU 風扇依 CPU 溫度控制");
            Assert.Contains(all, s => !s.UsedByControl);

            engine.UpdateConfig((c, _) => ConfigFactory.DisableAll(c));
            engine.Step(t0.AddSeconds(3));
            Assert.DoesNotContain(all, s => s.UsedByControl);
            engine.Shutdown();
        }
    }

    [Fact]
    public void ManualPowerLimitIsAppliedAndRestoredOnExit()
    {
        var (sim, hub) = CreateHub();
        using (hub)
        {
            var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(JournalPath), NullLog.Instance);
            engine.Initialize();
            engine.UpdateConfig((c, _) => c.PowerLimits[SimulationBench.PowerLimit] = new PowerLimitConfig { Mode = PowerLimitMode.Manual, LimitWatts = 300 });

            var t0 = DateTime.UtcNow;
            EngineSnapshot? s = null;
            for (var t = 1; t <= 3; t++)
            {
                s = engine.Step(t0.AddSeconds(t));
            }

            var limit = s!.PowerLimits.First(p => p.ChannelId == SimulationBench.PowerLimit);
            Assert.Equal(300, limit.LimitWatts);
            Assert.True(limit.Owned);

            engine.Shutdown();
            var channel = hub.PowerLimits.First(p => p.Id == SimulationBench.PowerLimit);
            Assert.Equal(350, channel.CurrentLimitWatts);
            Assert.False(File.Exists(JournalPath));
        }
    }
}

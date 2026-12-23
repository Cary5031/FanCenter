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
    public void LaptopFansRunTogetherWhenEitherSourceRunsHot()
    {
        var laptop = new FakeLaptop();
        using var hub = new HardwareHub(new IHardwareProvider[] { laptop }, NullLog.Instance);
        var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
        engine.Initialize();
        engine.UpdateConfig((c, _) =>
        {
            c.Fans[FakeLaptop.CpuFan].Mode = FanControlMode.Manual;
            c.Fans[FakeLaptop.CpuFan].ManualPercent = 70;
            c.Fans[FakeLaptop.GpuFan].Mode = FanControlMode.Manual;
            c.Fans[FakeLaptop.GpuFan].ManualPercent = 30;
        });

        var t0 = DateTime.UtcNow;
        var t = 0;
        EngineSnapshot Run(int seconds)
        {
            EngineSnapshot? s = null;
            for (var i = 0; i < seconds; i++)
            {
                s = engine.Step(t0.AddSeconds(++t));
            }

            return s!;
        }

        static double? Duty(EngineSnapshot s, string id) => s.Fans.First(f => f.FanId == id).CommandedPercent;

        var s = Run(5);
        Assert.Equal(30, Duty(s, FakeLaptop.GpuFan));
        Assert.True(s.FanSyncs.Single().Ready);
        Assert.False(s.FanSyncs.Single().Active);

        // CPU 過熱：短暫尖峰不同步，持續超過門檻才讓 GPU 風扇跟上 CPU 風扇
        laptop.Cpu = 90;
        s = Run(1);
        Assert.Equal(30, Duty(s, FakeLaptop.GpuFan));
        s = Run(4);
        Assert.True(s.FanSyncs.Single().Active);
        Assert.Equal(70, Duty(s, FakeLaptop.CpuFan));
        Assert.Equal(70, Duty(s, FakeLaptop.GpuFan));
        Assert.True(s.Fans.First(f => f.FanId == FakeLaptop.GpuFan).Following);
        Assert.False(s.Fans.First(f => f.FanId == FakeLaptop.CpuFan).Following);

        // 遲滯：降到門檻以下、但還在門檻 −5°C 以內，維持同步
        laptop.Cpu = 82;
        s = Run(5);
        Assert.Equal(70, Duty(s, FakeLaptop.GpuFan));

        // 持續低於門檻 −5°C 才解除：中途跳回門檻附近就重新計時
        laptop.Cpu = 70;
        s = Run(10);
        Assert.True(s.FanSyncs.Single().Active);
        laptop.Cpu = 83;
        s = Run(1);
        laptop.Cpu = 70;
        s = Run((int)ControlEngine.FanSyncReleaseSeconds - 1);
        Assert.True(s.FanSyncs.Single().Active);
        Assert.Equal(70, Duty(s, FakeLaptop.GpuFan));

        // 解除後各自回到自己的轉速
        s = Run(2);
        Assert.False(s.FanSyncs.Single().Active);
        Assert.Equal(30, Duty(s, FakeLaptop.GpuFan));
        Assert.Equal(70, Duty(s, FakeLaptop.CpuFan));

        // GPU 過熱同樣觸發；同步只會提高轉速，比較快的 CPU 風扇不受影響
        laptop.Gpu = 88;
        s = Run(5);
        Assert.True(s.FanSyncs.Single().Active);
        Assert.Equal(70, Duty(s, FakeLaptop.CpuFan));
        Assert.Equal(70, Duty(s, FakeLaptop.GpuFan));

        // 關閉同步
        engine.UpdateConfig((c, _) => c.FanSync.Enabled = false);
        s = Run(2);
        Assert.False(s.FanSyncs.Single().Active);
        Assert.Equal(30, Duty(s, FakeLaptop.GpuFan));
        engine.Shutdown();
    }

    [Fact]
    public void FanSyncNeverTakesOverAnAutoFan()
    {
        var laptop = new FakeLaptop { Cpu = 95 };
        using var hub = new HardwareHub(new IHardwareProvider[] { laptop }, NullLog.Instance);
        var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
        engine.Initialize();
        engine.UpdateConfig((c, _) =>
        {
            c.Fans[FakeLaptop.CpuFan].Mode = FanControlMode.Manual;
            c.Fans[FakeLaptop.CpuFan].ManualPercent = 80;
        });

        EngineSnapshot? s = null;
        var t0 = DateTime.UtcNow;
        for (var t = 1; t <= 10; t++)
        {
            s = engine.Step(t0.AddSeconds(t));
        }

        // GPU 風扇維持自動（由 EC 控制）：同步不會替使用者接管它
        Assert.False(s!.FanSyncs.Single().Ready);
        Assert.False(s.FanSyncs.Single().Active);
        Assert.False(s.Fans.First(f => f.FanId == FakeLaptop.GpuFan).Controlled);
        engine.Shutdown();
    }

    [Fact]
    public void FansOnTheSameGraphicsCardRunTogether()
    {
        var gpu = new FakeGpu { HotSpot = 85 };
        using var hub = new HardwareHub(new IHardwareProvider[] { gpu }, NullLog.Instance);
        var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
        engine.Initialize();

        // 兩個風扇各自的條件算出不同的需求（實機上是兩個風扇學到不同的模型）：風扇 1 認為已超標、風扇 2 認為還有餘裕
        static ThermalConstraintConfig Hot(double target) => new()
        {
            SensorId = FakeGpu.HotSpotId,
            Role = SensorRole.GpuHotSpotTemperature,
            Label = "熱點",
            Target = target,
            Critical = 102,
            UseModel = false,
        };
        engine.UpdateConfig((c, _) =>
        {
            foreach (var (fan, target) in new[] { (FakeGpu.Fan1, 80.0), (FakeGpu.Fan2, 95.0) })
            {
                c.Fans[fan].Mode = FanControlMode.Smart;
                c.Fans[fan].MinPercent = 30;
                c.Fans[fan].Smart.Constraints.Add(Hot(target));
            }
        });

        var t0 = DateTime.UtcNow;
        var t = 0;
        EngineSnapshot Run(int seconds)
        {
            EngineSnapshot? s = null;
            for (var i = 0; i < seconds; i++)
            {
                s = engine.Step(t0.AddSeconds(++t));
            }

            return s!;
        }

        var s = Run(60);
        var leader = s.Fans.First(f => f.FanId == FakeGpu.Fan1);
        var follower = s.Fans.First(f => f.FanId == FakeGpu.Fan2);
        Assert.True(leader.CommandedPercent > 50, $"風扇 1 {leader.CommandedPercent:0}%");
        Assert.True(follower.Smart!.OwnDemand < leader.CommandedPercent - 10, $"風扇 2 自己的需求 {follower.Smart.OwnDemand:0}%，風扇 1 {leader.CommandedPercent:0}%");
        Assert.True(Math.Abs(leader.CommandedPercent!.Value - follower.CommandedPercent!.Value) <= 1, $"兩個風扇應一起運轉：{leader.CommandedPercent:0}% / {follower.CommandedPercent:0}%");
        Assert.True(follower.Following);
        Assert.False(leader.Following);
        Assert.Contains("同卡風扇同步：跟隨 GPU 風扇 1", follower.Status);
        Assert.Empty(s.FanSyncs); // 筆電的雙風扇同步狀態不受影響

        // 使用者把風扇 2 改成手動：使用者指定的轉速優先，不再跟隨
        engine.UpdateConfig((c, _) =>
        {
            c.Fans[FakeGpu.Fan2].Mode = FanControlMode.Manual;
            c.Fans[FakeGpu.Fan2].ManualPercent = 40;
        });
        s = Run(3);
        follower = s.Fans.First(f => f.FanId == FakeGpu.Fan2);
        Assert.Equal(40, follower.CommandedPercent);
        Assert.False(follower.Following);
        engine.Shutdown();
    }

    [Fact]
    public void SleepingGpuDoesNotReleaseTheLaptopFans()
    {
        // 筆電獨顯休眠時沒有 GPU 溫度是正常的：共用散熱模組的風扇繼續依 CPU 溫度控制
        var laptop = new FakeLaptop();
        using var hub = new HardwareHub(new IHardwareProvider[] { laptop }, NullLog.Instance);
        var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), new RecoveryJournal(null), NullLog.Instance);
        engine.Initialize();
        engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
        var t0 = DateTime.UtcNow;
        EngineSnapshot? s = null;
        for (var t = 1; t <= 60; t++)
        {
            laptop.GpuFresh = t < 10;
            s = engine.Step(t0.AddSeconds(t));
        }

        Assert.All(s!.Fans, f => Assert.True(f.Controlled, $"{f.FanId}：{f.Status}"));
        engine.Shutdown();
    }

    /// <summary>測試用獨立顯示卡：熱點溫度可直接設定，兩個吹同一片散熱器的可控風扇。</summary>
    private sealed class FakeGpu : IHardwareProvider
    {
        public const string Id = "gpu:test#0";
        public const string Fan1 = Id + "/fan/1";
        public const string Fan2 = Id + "/fan/2";
        public const string HotSpotId = Id + "/hotspot";
        private Sensor? _hot;

        public double HotSpot { get; set; } = 60;

        public string Name => "測試顯示卡";

        public string Status => "運作中";

        public bool IsActive => true;

        public void Open(HardwareRegistry registry)
        {
            var device = registry.GetOrAdd(Id, "測試顯示卡", DeviceKind.Gpu);
            _hot = new Sensor(HotSpotId, "GPU Hot Spot", SensorKind.Temperature, device, Name) { Role = SensorRole.GpuHotSpotTemperature };
            device.Sensors.Add(_hot);
            device.Fans.Add(new FakeFan(Fan1, "GPU 風扇 1", device));
            device.Fans.Add(new FakeFan(Fan2, "GPU 風扇 2", device));
            registry.MarkChanged();
        }

        public void Update(DateTime nowUtc) => _hot!.SetValue(HotSpot, nowUtc);

        public void Dispose()
        {
        }
    }

    /// <summary>測試用筆電：CPU／GPU 溫度可直接設定，兩個共用散熱模組的可控風扇。</summary>
    private sealed class FakeLaptop : IHardwareProvider
    {
        public const string CpuFan = "laptop:test/fan/cpu";
        public const string GpuFan = "laptop:test/fan/gpu";
        private Sensor? _cpu;
        private Sensor? _gpu;

        public double Cpu { get; set; } = 60;

        public double Gpu { get; set; } = 60;

        public bool GpuFresh { get; set; } = true;

        public string Name => "測試筆電";

        public string Status => "運作中";

        public bool IsActive => true;

        public void Open(HardwareRegistry registry)
        {
            var device = registry.GetOrAdd("laptop:test", "測試筆電", DeviceKind.Laptop);
            _cpu = new Sensor("laptop:test/cpu-temp", "CPU", SensorKind.Temperature, device, Name) { Role = SensorRole.CpuTemperature };
            _gpu = new Sensor("laptop:test/gpu-temp", "GPU", SensorKind.Temperature, device, Name) { Role = SensorRole.GpuCoreTemperature };
            device.Sensors.Add(_cpu);
            device.Sensors.Add(_gpu);
            device.Fans.Add(new FakeFan(CpuFan, "CPU 風扇", device));
            device.Fans.Add(new FakeFan(GpuFan, "GPU 風扇", device));
            registry.MarkChanged();
        }

        public void Update(DateTime nowUtc)
        {
            _cpu!.SetValue(Cpu, nowUtc);
            if (GpuFresh)
            {
                _gpu!.SetValue(Gpu, nowUtc);
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeFan(string id, string name, Device device) : IFanChannel
    {
        public string Id => id;

        public string Name => name;

        public Device Device => device;

        public bool CanControl => true;

        public double MinPercent => 0;

        public double MaxPercent => 100;

        public bool AllowsZero => true;

        public Sensor? RpmSensor => null;

        public Sensor? DutySensor => null;

        public bool IsSoftwareControlled { get; private set; }

        public double? LastCommandedPercent { get; private set; }

        public void SetPercent(double percent)
        {
            LastCommandedPercent = percent;
            IsSoftwareControlled = true;
        }

        public void Release()
        {
            LastCommandedPercent = null;
            IsSoftwareControlled = false;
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

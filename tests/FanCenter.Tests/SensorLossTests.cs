using System.Reflection;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Lhm;
using FanCenter.Core.Hardware.Minisforum;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Model;
using LibreHardwareMonitor.Hardware;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.I2CSMBus.Interop;
using RAMSPDToolkit.SPD;
using Sensor = FanCenter.Core.Model.Sensor;

namespace FanCenter.Tests;

/// <summary>
/// 過熱保護用的溫度讀不到時，不能默默失去保護，也不能讓其他溫度變得更熱。
/// 全部是軟體模擬：模擬的顯示卡、假的 EC，以及接在軟體 SMBus 上的真正 LHM 記憶體類別。
/// </summary>
public sealed class SensorLossTests
{
    private const string AuxId = "mb:f8bac/fan/aux";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [Fact]
    public void FailedMemoryReadsAreNotMistakenForFreshData()
    {
        // LHM 讀取失敗時保留上一次的值：舊版把它當成剛讀到的，記憶體實際 90°C、畫面仍是 50°C、副風扇停在 14%
        var bus = new SpdBus { Celsius = 50 };
        var ec = new FakeEc();
        using var hub = X1Hub(ec, new LhmMemory(bus), new ConstantSsd());
        var engine = Start(hub, new AppConfig());
        engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
        var clock = new Clock(engine);
        var dimm = hub.Sensors.First(s => s.Role == SensorRole.MemoryModuleTemperature).Id;
        Assert.Equal(50, clock.Run(60).Value(dimm));
        Assert.Equal(14, ec.Duties(X1ProEc.Aux)[0]);

        // 偶爾失敗一次：讀值與轉速都不受影響
        bus.Fails = true;
        Assert.Equal(50, clock.Run(3).Value(dimm));
        bus.Fails = false;
        clock.Run(40);
        Assert.Equal(14, ec.Duties(X1ProEc.Aux)[0]);

        bus.Fails = true;
        bus.Celsius = 90;
        var s = clock.Run(60);
        Assert.Null(s.Value(dimm));
        Assert.Equal(60, ec.Duties(X1ProEc.Aux)[0]);
        Assert.Contains(s.Alerts, a => a.Key == "sensor-lost:" + AuxId);

        bus.Fails = false;
        Assert.Equal(90, clock.Run(5).Value(dimm));
        Assert.Equal(100, ec.Duties(X1ProEc.Aux)[0]);
        engine.Shutdown();
    }

    [Theory]
    [InlineData("_gHot", 0.55, 0.95)]  // 記憶體吃重的負載，記憶體接面溫度還在
    [InlineData("_gCore", 0.78, 0.30)] // LLM 負載，熱點還在
    [InlineData("_gMem", 0.78, 0.30)]
    public void LosingOneGpuTemperatureDoesNotMakeTheOthersHotter(string lost, double core, double memory)
    {
        var (sim, plant, hub, engine) = Card(core, memory);
        using (hub)
        {
            var clock = new Clock(engine);
            clock.Run(1500);
            var (hotBefore, memoryBefore) = (plant.HotSpot, plant.Memory);
            Lose(sim, lost);
            clock.Run(300);
            double hot = 0, mem = 0;
            for (var i = 0; i < 1500; i++)
            {
                var fan = clock.Run(1).Fans.First(f => f.FanId == SimulationBench.GpuFan);
                Assert.True(fan.Controlled, $"風扇被交還驅動程式：{fan.Status}");
                hot = Math.Max(hot, plant.HotSpot);
                mem = Math.Max(mem, plant.Memory);
            }

            engine.Shutdown();
            Assert.True(hot <= hotBefore + 3 && mem <= memoryBefore + 3, $"遺失 {lost}：熱點 {hotBefore:0.0} → {hot:0.0}°C，記憶體 {memoryBefore:0.0} → {mem:0.0}°C");
        }
    }

    [Fact]
    public void LosingHotSpotAndMemoryTogetherStillCoolsTheCard()
    {
        // 熱點與記憶體接面來自同一次 NVAPI 讀取，失敗時會一起消失。只剩核心溫度（目標 89°C）時，舊版熱點到 106°C、顯示卡降頻
        var (sim, plant, hub, engine) = Card(0.78, 0.30);
        using (hub)
        {
            var clock = new Clock(engine);
            clock.Run(900);
            Lose(sim, "_gHot");
            Lose(sim, "_gMem");
            double hot = 0;
            for (var i = 0; i < 1800; i++)
            {
                clock.Run(1);
                hot = Math.Max(hot, plant.HotSpot);
            }

            Assert.True(hot <= 99, $"熱點最高 {hot:0.0}°C");

            // 沒有負載時不需要吵
            sim.OverridePhase = new WorkloadPhase(1e9, "閒置", 0, 0, 0.05);
            var idle = clock.Run(300).Fans.First(f => f.FanId == SimulationBench.GpuFan);
            Assert.True(idle.CommandedPercent <= 31, $"閒置時 {idle.CommandedPercent:0}%");
            engine.Shutdown();
        }
    }

    [Theory]
    [InlineData(0.95, 0.35)] // 熱點需要接近全速
    [InlineData(0.55, 0.95)] // 記憶體接面需要接近全速
    [InlineData(0.80, 0.95)]
    public void FansDoNotSlowDownWhenTheHottestTemperaturesDisappearUnderHeavyLoad(double core, double memory)
    {
        // 風扇已經為了讀不到的那個溫度接近全速：固定的最低轉速（70%）反而會讓它慢下來
        var (sim, plant, hub, engine) = Card(core, memory);
        using (hub)
        {
            var clock = new Clock(engine);
            clock.Run(1500);
            var (hotBefore, memoryBefore) = (plant.HotSpot, plant.Memory);
            Lose(sim, "_gHot");
            Lose(sim, "_gMem");
            double hot = 0, mem = 0;
            for (var i = 0; i < 1800; i++)
            {
                clock.Run(1);
                hot = Math.Max(hot, plant.HotSpot);
                mem = Math.Max(mem, plant.Memory);
            }

            engine.Shutdown();
            // 離目標（90°C）還遠的那一個可以上升，接近或超過的不行
            Assert.True(
                hot <= Math.Max(90, hotBefore + 3.5) && mem <= Math.Max(90, memoryBefore + 3.5),
                $"熱點 {hotBefore:0.0} → {hot:0.0}°C，記憶體 {memoryBefore:0.0} → {mem:0.0}°C");
        }
    }

    [Fact]
    public void AModuleOverTheLimitThatBecomesUnreadableKeepsFullSpeed()
    {
        var bus = new SpdBus { Celsius = 76 };
        var ec = new FakeEc();
        using var hub = X1Hub(ec, new LhmMemory(bus), new ConstantSsd());
        var engine = Start(hub, new AppConfig());
        engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
        var clock = new Clock(engine);
        clock.Run(30);
        Assert.Equal(100, ec.Duties(X1ProEc.Aux)[0]);
        bus.Fails = true;
        foreach (var seconds in new[] { 30, 60 })
        {
            clock.Run(seconds);
            Assert.True(ec.Duties(X1ProEc.Aux)[0] >= 95, $"最後已知 76°C（極限 75°C），讀不到之後降到 {ec.Duties(X1ProEc.Aux)[0]}%");
        }

        engine.Shutdown();
    }

    [Fact]
    public void TheHeldSpeedBelongsToTheLostTemperatureOnly()
    {
        // SSD 短暫過熱讓副風扇全速，這時有一條記憶體讀不到：SSD 降溫後只需要安全轉速，不是一直全速
        var sensors = new FakeThermalProvider { Dimm1 = 50, Dimm2 = 52 };
        var ec = new FakeEc();
        using var hub = X1Hub(ec, sensors);
        var engine = Start(hub, new AppConfig());
        engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
        var clock = new Clock(engine);
        clock.Run(30);
        sensors.Ssd = 84;
        clock.Run(30);
        Assert.Equal(100, ec.Duties(X1ProEc.Aux)[0]);
        sensors.ModulesFresh = false;
        clock.Run(30);
        sensors.Ssd = 45;
        clock.Run(300);
        Assert.Equal(60, ec.Duties(X1ProEc.Aux)[0]);

        // 記憶體自己超過極限之後時有時無、而且已經降溫：讀到新的值就更新，不會一直全速
        sensors.ModulesFresh = true;
        (sensors.Dimm1, sensors.Dimm2) = (77, 77);
        clock.Run(30);
        Assert.Equal(100, ec.Duties(X1ProEc.Aux)[0]);
        sensors.ModulesFresh = false;
        clock.Run(60);
        Assert.Equal(100, ec.Duties(X1ProEc.Aux)[0]);
        (sensors.Dimm1, sensors.Dimm2) = (45, 45);
        for (var t = 0; t < 600; t++)
        {
            sensors.ModulesFresh = t % 28 >= 9;
            clock.Run(1);
        }

        Assert.True(ec.Duties(X1ProEc.Aux)[0] <= 60, $"已經 45°C，風扇 {ec.Duties(X1ProEc.Aux)[0]}%");
        engine.Shutdown();
    }

    [Theory]
    [InlineData(0.95, 0.35)]
    [InlineData(0.80, 0.95)]
    public void ASecondLossUnderLoadKeepsTheSpeedToo(double core, double memory)
    {
        // 閒置時先少了記憶體接面，之後滿載、熱點也讀不到
        var (sim, plant, hub, engine) = Card(core, memory);
        using (hub)
        {
            var clock = new Clock(engine);
            sim.OverridePhase = new WorkloadPhase(1e9, "閒置", 0, 0, 0.05);
            clock.Run(300);
            Lose(sim, "_gMem");
            clock.Run(60);
            sim.OverridePhase = null;
            clock.Run(1200);
            var before = plant.HotSpot;
            Lose(sim, "_gHot");
            double hot = 0;
            for (var i = 0; i < 1200; i++)
            {
                clock.Run(1);
                hot = Math.Max(hot, plant.HotSpot);
            }

            engine.Shutdown();
            Assert.True(hot <= Math.Max(90, before) + 3.5, $"熱點 {before:0.0} → {hot:0.0}°C");
        }
    }

    [Fact]
    public void AllConditionsLostKeepsTheSpeedTheyNeeded()
    {
        // 副風扇只有記憶體的條件，兩條都超過極限後一起讀不到：不是降到安全轉速
        var sensors = new FakeThermalProvider { Dimm1 = 77, Dimm2 = 77 };
        var ec = new FakeEc();
        using var hub = X1Hub(ec, sensors);
        var engine = Start(hub, new AppConfig());
        engine.UpdateConfig((c, r) =>
        {
            ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false);
            c.Fans[AuxId].Smart.Constraints.RemoveAll(k => k.Role == SensorRole.StorageTemperature);
        });
        var clock = new Clock(engine);
        clock.Run(30);
        sensors.ModulesFresh = false;
        clock.Run(120);
        Assert.Equal(100, ec.Duties(X1ProEc.Aux)[0]);
        engine.Shutdown();
    }

    [Fact]
    public void GpuTemperaturesThatNeverAppearAreReportedToo()
    {
        // LHM 只在啟動時判斷一次能不能讀熱點；那時 NVAPI 還沒準備好，整個執行期間都不會有熱點與記憶體接面
        AppConfig config;
        var (_, _, firstHub, first) = Card(0.78, 0.30);
        using (firstHub)
        {
            new Clock(first).Run(5);
            config = first.Config.Clone();
            first.Shutdown();
        }

        var plant = new GpuThermalPlant { IdlePower = 5, MemPowerBase = 3, G0 = 0.5, G1 = 12, DieResistance = 0.03, HotSpotResistance = 0.1 };
        var sim = new SimulatedProvider(new WorkloadScript(new[] { new WorkloadPhase(1e9, "負載", 0.78, 0.30, 0.15) }), seed: 3, gpu: plant);
        using var hub = new HardwareHub(new IHardwareProvider[] { new WithoutHotSpot(sim) }, NullLog.Instance);
        var engine = Start(hub, config);
        var clock = new Clock(engine);
        double hot = 0;
        EngineSnapshot? s = null;
        for (var i = 0; i < 1500; i++)
        {
            s = clock.Run(1);
            hot = Math.Max(hot, plant.HotSpot);
        }

        Assert.True(hot <= 100, $"熱點最高 {hot:0.0}°C");
        Assert.Contains(s!.Alerts, a => a.Key == "sensor-lost:" + SimulationBench.GpuFan);
        engine.Shutdown();
    }

    [Fact]
    public void TheAlertEndsWhenTheDeviceIsNoLongerWatched()
    {
        var (sim, _, hub, engine) = Card(0.78, 0.30);
        using (hub)
        {
            var clock = new Clock(engine);
            clock.Run(60);
            Lose(sim, "_gHot");
            Assert.Contains(clock.Run(60).Alerts, a => a.Key.StartsWith("sensor-lost:", StringComparison.Ordinal));
            engine.UpdateConfig((c, _) => c.DisabledDevices.Add(SimulationBench.GpuId));
            Assert.DoesNotContain(clock.Run(120).Alerts, a => a.Key.StartsWith("sensor-lost:", StringComparison.Ordinal));
            engine.Shutdown();
        }
    }

    [Fact]
    public void AHeldPowerLimitDoesNotKeepTheFansLoudAtIdle()
    {
        // 功耗降載中熱點讀不到：上限保持不動，但沒有負載時風扇不必停在上限
        var (sim, _, hub, engine) = Card(1.0, 0.60);
        using (hub)
        {
            engine.UpdateConfig((c, r) =>
            {
                ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: true);
                foreach (var fan in r.Fans.Where(f => f.Device.Kind == DeviceKind.Gpu))
                {
                    c.Fans[fan.Id].MaxPercent = 45;
                }
            });
            var clock = new Clock(engine);
            var limited = clock.Run(1200).PowerLimits.First(p => p.ChannelId == SimulationBench.PowerLimit).LimitWatts;
            Assert.True(limited < 340, $"上限 {limited} W");
            Lose(sim, "_gHot");
            sim.OverridePhase = new WorkloadPhase(1e9, "閒置", 0, 0, 0.05);
            var idle = clock.Run(600);
            Assert.True(idle.PowerLimits.First(p => p.ChannelId == SimulationBench.PowerLimit).LimitWatts <= limited + 1, "熱點讀不到時不恢復功耗上限");
            var duty = idle.Fans.First(f => f.FanId == SimulationBench.GpuFan).CommandedPercent;
            Assert.True(duty <= 31, $"閒置時風扇 {duty:0}%");
            engine.Shutdown();
        }
    }

    [Fact]
    public void CriticalTemperatureStillForcesFullSpeedWhileAnotherIsLost()
    {
        using var rig = new Rig();
        rig.Card.Set(hot: 75, memory: 92, core: 60);
        rig.Clock.Run(60);
        rig.Card.Hot = null;
        rig.Clock.Run(30);
        rig.Card.Memory = 107; // 臨界 106、硬體極限 108
        var fan = rig.Fan(rig.Clock.Run(5));
        Assert.True(fan.Emergency, fan.Status);
        Assert.Equal(100, fan.CommandedPercent);
    }

    [Fact]
    public void PowerIsNotRestoredWhileTheLimitingTemperatureIsUnreadable()
    {
        // 熱點讓功耗降載之後讀不到了：核心與記憶體很涼不代表熱點有餘裕
        var governor = new PowerGovernor();
        GovernorInput Input(double limit, double? hot) => new()
        {
            CurrentLimit = limit, UpperLimit = 350, LowerLimit = 230, FansSaturated = hot is not null,
            Constraints = new[] { new GovernorConstraint("熱點", hot, 88, 102), new GovernorConstraint("核心", 60, 78, 90) },
        };
        var limit = 350.0;
        for (var t = 0; t < 30; t++)
        {
            limit = governor.Step(Input(limit, 95)).Limit;
        }

        Assert.True(limit < 340, $"上限 {limit}");
        var held = limit;
        for (var t = 0; t < 300; t++)
        {
            limit = governor.Step(Input(limit, null)).Limit;
        }

        Assert.Equal(held, limit);

        // 讀得到、而且確實有餘裕才恢復
        for (var t = 0; t < 300; t++)
        {
            limit = governor.Step(new GovernorInput
            {
                CurrentLimit = limit, UpperLimit = 350, LowerLimit = 230,
                Constraints = new[] { new GovernorConstraint("熱點", 70, 88, 102), new GovernorConstraint("核心", 60, 78, 90) },
            }).Limit;
        }

        Assert.Equal(350, limit);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(29)]
    public void AnIntermittentTemperatureDoesNotToggleTheFan(int period)
    {
        // 每 17–29 秒才讀到一次：只在一開始提高轉速，之後不反覆切換、不洗版記錄
        using var rig = new Rig();
        rig.Card.Set(hot: 80, memory: 80, core: 68, power: 250);
        rig.Clock.Run(300);
        var lines = rig.Log.Count;
        var changes = 0;
        bool? floor = null;
        for (var t = 0; t < 3600; t++)
        {
            rig.Card.Hot = t % period == 0 ? 80 : null;
            var active = rig.Fan(rig.Clock.Run(1)).Status.Contains("讀不到", StringComparison.Ordinal);
            changes += floor is bool was && was != active ? 1 : 0;
            floor = active;
        }

        Assert.True(changes <= 1 && rig.Log.Count - lines <= 3, $"切換 {changes} 次，{rig.Log.Count - lines} 行記錄");
    }

    [Fact]
    public void AMissedReadingRightAfterSleepIsTolerated()
    {
        using var rig = new Rig();
        rig.Card.Set(hot: 84, memory: 80, core: 70, power: 250);
        rig.Clock.Run(300);
        rig.Card.Hot = null;
        rig.Clock.Jump(8 * 3600);
        rig.Card.Hot = 84;
        var fan = rig.Fan(rig.Clock.Run(1));
        Assert.DoesNotContain("讀不到", fan.Status);
        Assert.False(fan.Emergency, fan.Status);
    }

    [Fact]
    public void ASleepingGpuIsNotALostSensorForTheAuxFan()
    {
        // 使用者把顯示卡溫度也加進副風扇的條件：顯示卡休眠時整張卡都沒有資料，不是故障
        var card = new GraphicsCard();
        var ec = new FakeEc();
        using var hub = X1Hub(ec, new FakeThermalProvider(), card);
        var engine = Start(hub, new AppConfig());
        engine.UpdateConfig((c, r) =>
        {
            ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false);
            c.Fans[AuxId].Smart.Constraints.Add(new ThermalConstraintConfig { SensorId = GraphicsCard.CoreId, Role = SensorRole.GpuCoreTemperature, Target = 78, Critical = 90, UseModel = false });
        });
        var clock = new Clock(engine);
        clock.Run(60);
        card.Polled = false;
        var fan = clock.Run(300).Fans.First(f => f.FanId == AuxId);
        Assert.True(ec.Duties(X1ProEc.Aux)[0] < 60, fan.Status);
        engine.Shutdown();
    }

    [Fact]
    public void MemoryModulesThatAreNeverDetectedUseTheSafeSpeed()
    {
        // 設定裡有兩條模組，這次啟動 LHM 卻沒偵測到（約 10 秒後就放棄）：舊版只看 SSD，整個執行期間都停在 14%
        AppConfig config;
        using (var first = X1Hub(new FakeEc(), new FakeThermalProvider()))
        {
            var setup = Start(first, new AppConfig());
            setup.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
            new Clock(setup).Run(5);
            config = setup.Config.Clone();
            setup.Shutdown();
        }

        var ec = new FakeEc();
        using var hub = X1Hub(ec, new ConstantSsd("storage:t-force#0/disk/temp"));
        var engine = Start(hub, config);
        var clock = new Clock(engine);
        clock.Run(30);
        Assert.True(ec.Duties(X1ProEc.Aux)[0] < 60, "剛啟動時先等偵測完成");
        var s = clock.Run(60);
        Assert.Equal(60, ec.Duties(X1ProEc.Aux)[0]);
        Assert.Contains(s.Alerts, a => a.Key == "sensor-lost:" + AuxId);
        engine.Shutdown();
    }

    // ───────────── 測試用硬體 ─────────────

    private static ControlEngine Start(HardwareHub hub, AppConfig config, ILogSink? log = null)
    {
        var engine = new ControlEngine(hub, config, new ModelStore(null), new RecoveryJournal(null), log ?? NullLog.Instance);
        engine.Initialize();
        return engine;
    }

    private static HardwareHub X1Hub(FakeEc ec, params IHardwareProvider[] sensors) =>
        new(sensors.Append(new MinisforumEcProvider(NullLog.Instance, allowControl: true, new X1ProFanControlPeer(() => false), () => ec)), NullLog.Instance);

    /// <summary>散熱較差的外接 RTX 3090（同 OptimisticModelRegressionTests），熱點與記憶體目標 90°C、核心 89°C。</summary>
    private static (SimulatedProvider Sim, GpuThermalPlant Plant, HardwareHub Hub, ControlEngine Engine) Card(double core, double memory)
    {
        var plant = new GpuThermalPlant { IdlePower = 5, MemPowerBase = 3, G0 = 0.5, G1 = 12, DieResistance = 0.03, HotSpotResistance = 0.1 };
        var sim = new SimulatedProvider(new WorkloadScript(new[] { new WorkloadPhase(1e9, "負載", core, memory, 0.15) }), seed: 3, gpu: plant);
        var hub = new HardwareHub(new IHardwareProvider[] { sim }, NullLog.Instance);
        var engine = Start(hub, new AppConfig());
        engine.UpdateConfig((c, r) =>
        {
            ConfigFactory.EnableSmart(c, r, AcousticProfile.Performance, includePower: false);
            foreach (var fan in r.Fans.Where(f => f.Device.Kind == DeviceKind.Gpu))
            {
                foreach (var k in c.Fans[fan.Id].Smart.Constraints)
                {
                    ConfigFactory.SetTarget(k, k.Role == SensorRole.GpuCoreTemperature ? 89 : 90, AcousticProfile.Performance);
                }
            }
        });
        return (sim, plant, hub, engine);
    }

    /// <summary>模擬顯示卡，但啟動時就沒有熱點與記憶體接面的感測器。</summary>
    private sealed class WithoutHotSpot(SimulatedProvider sim) : IHardwareProvider
    {
        public string Name => sim.Name;

        public string Status => sim.Status;

        public bool IsActive => sim.IsActive;

        public void Open(HardwareRegistry registry)
        {
            sim.Open(registry);
            var gpu = registry.Devices.First(d => d.Kind == DeviceKind.Gpu);
            gpu.Sensors.RemoveAll(s => s.Role is SensorRole.GpuHotSpotTemperature or SensorRole.GpuMemoryTemperature);
            registry.MarkChanged();
        }

        public void Update(DateTime nowUtc) => sim.Update(nowUtc);

        public void Dispose() => sim.Dispose();
    }

    /// <summary>讓模擬顯示卡的一個感測器從此不再更新。</summary>
    private static void Lose(SimulatedProvider sim, string field)
    {
        var f = typeof(SimulatedProvider).GetField(field, Any)!;
        var s = (Sensor)f.GetValue(sim)!;
        f.SetValue(sim, new Sensor(s.Id + "-detached", s.Name, s.Kind, s.Device, s.Source));
    }

    private sealed class Clock(ControlEngine engine)
    {
        private readonly DateTime _start = DateTime.UtcNow;
        private double _seconds;

        public EngineSnapshot Run(int seconds)
        {
            EngineSnapshot? s = null;
            for (var i = 0; i < seconds; i++)
            {
                s = Jump(1);
            }

            return s!;
        }

        public EngineSnapshot Jump(double seconds) => engine.Step(_start.AddSeconds(_seconds += seconds))!;
    }

    private sealed class CountingLog : ILogSink
    {
        public int Count { get; private set; }

        public void Write(LogLevel level, string message, Exception? exception = null) => Count++;
    }

    private sealed class Rig : IDisposable
    {
        private readonly HardwareHub _hub;
        private readonly ControlEngine _engine;

        public Rig()
        {
            _hub = new HardwareHub(new IHardwareProvider[] { Card }, Log);
            _engine = Start(_hub, new AppConfig(), Log);
            _engine.UpdateConfig((c, r) => ConfigFactory.EnableSmart(c, r, AcousticProfile.Balanced, includePower: false));
            Clock = new Clock(_engine);
        }

        public GraphicsCard Card { get; } = new();

        public CountingLog Log { get; } = new();

        public Clock Clock { get; }

        public FanState Fan(EngineSnapshot s) => s.Fans.First(f => f.FanId == GraphicsCard.FanId);

        public void Dispose()
        {
            _engine.Shutdown();
            _hub.Dispose();
        }
    }

    /// <summary>溫度可直接設定的顯示卡；null＝這次沒讀到（和實際的 provider 一樣呼叫 SetValue(null)）。</summary>
    private sealed class GraphicsCard : IHardwareProvider
    {
        private const string Id = "gpu:card#0";
        public const string FanId = Id + "/fan/1";
        public const string CoreId = Id + "/core";
        private Device _device = null!;
        private Sensor _hot = null!, _memory = null!, _core = null!, _power = null!;

        public double? Hot { get; set; } = 60;

        public double? Memory { get; set; } = 60;

        public double? Core { get; set; } = 50;

        public double Power { get; set; } = 100;

        /// <summary>false：整張卡都不輪詢（休眠）。</summary>
        public bool Polled { get; set; } = true;

        public string Name => "測試顯示卡";

        public string Status => "運作中";

        public bool IsActive => true;

        public void Set(double hot, double memory, double core, double power = 100) => (Hot, Memory, Core, Power) = (hot, memory, core, power);

        public void Open(HardwareRegistry registry)
        {
            _device = registry.GetOrAdd(Id, "測試顯示卡", DeviceKind.Gpu);
            _hot = Add("/hot", SensorKind.Temperature, SensorRole.GpuHotSpotTemperature);
            _memory = Add("/memory", SensorKind.Temperature, SensorRole.GpuMemoryTemperature);
            _core = Add("/core", SensorKind.Temperature, SensorRole.GpuCoreTemperature);
            _power = Add("/power", SensorKind.Power, SensorRole.GpuPower);
            _device.Fans.Add(new CardFan(_device));
            registry.MarkChanged();
        }

        private Sensor Add(string key, SensorKind kind, SensorRole role)
        {
            var sensor = new Sensor(Id + key, key[1..], kind, _device, Name) { Role = role, RolePriority = 1 };
            _device.Sensors.Add(sensor);
            return sensor;
        }

        public void Update(DateTime nowUtc)
        {
            if (!Polled)
            {
                return;
            }

            _hot.SetValue(Hot, nowUtc);
            _memory.SetValue(Memory, nowUtc);
            _core.SetValue(Core, nowUtc);
            _power.SetValue(Power, nowUtc);
        }

        public void Dispose()
        {
        }

        private sealed class CardFan(Device device) : IFanChannel
        {
            public string Id => FanId;

            public string Name => "GPU 風扇 1";

            public Device Device => device;

            public bool CanControl => true;

            public double MinPercent => 30;

            public double MaxPercent => 100;

            public bool AllowsZero => false;

            public Sensor? RpmSensor => null;

            public Sensor? DutySensor => null;

            public bool IsSoftwareControlled => LastCommandedPercent is not null;

            public double? LastCommandedPercent { get; private set; }

            public void SetPercent(double percent) => LastCommandedPercent = percent;

            public void Release() => LastCommandedPercent = null;
        }
    }

    private sealed class ConstantSsd(string id = "storage:ssd#0/disk/temp") : IHardwareProvider
    {
        private Sensor? _sensor;

        public string Name => "測試 SSD";

        public string Status => "運作中";

        public bool IsActive => true;

        public void Open(HardwareRegistry registry)
        {
            var device = registry.GetOrAdd(id.Split('/')[0], "SSD", DeviceKind.Storage);
            _sensor = new Sensor(id, "複合溫度 (Composite)", SensorKind.Temperature, device, Name) { Role = SensorRole.StorageTemperature, RolePriority = 1 };
            device.Sensors.Add(_sensor);
            registry.MarkChanged();
        }

        public void Update(DateTime nowUtc) => _sensor!.SetValue(45, nowUtc);

        public void Dispose()
        {
        }
    }

    /// <summary>純軟體的 SMBus，上面有一顆 DDR5 SPD（SPD5118）；不碰任何硬體。</summary>
    private sealed class SpdBus : SMBusInterface
    {
        private byte _page;

        public double Celsius { get; set; }

        /// <summary>true：每次存取都失敗（匯流排被占用、模組沒有回應）。</summary>
        public bool Fails { get; set; }

        private byte Register(int register) => register switch
        {
            5 => 0x02, // 裝置能力：有溫度感測器
            11 => _page,
            >= 0x80 => ((_page * 128) + (register & 0x7F)) == 2 ? (byte)0x12 : (byte)1, // 第 2 個位元組 0x12＝DDR5
            49 => (byte)((int)(Celsius * 16) & 0xFF),
            50 => (byte)((int)(Celsius * 16) >> 8),
            _ => 0,
        };

        protected override int I2CSMBusXfer(byte address, byte readWrite, byte command, int size, SMBusData data)
        {
            if (Fails)
            {
                return -5;
            }

            if (readWrite != 1)
            {
                _page = command == 11 ? (byte)(data.ByteData & 7) : _page;
            }
            else if (size == 3)
            {
                data.Word = (ushort)(Register(command) | (Register(command + 1) << 8));
            }
            else
            {
                data.ByteData = Register(command);
            }

            return 0;
        }

        protected override int I2CXfer(byte address, byte readWrite, int? size, byte[] data) => -1;
    }

    /// <summary>以真正的 <see cref="LhmProvider"/> 讀取真正的 LHM 記憶體類別（接在 <see cref="SpdBus"/> 上），不會開啟 Computer。</summary>
    private sealed class LhmMemory(SpdBus bus) : IHardwareProvider
    {
        private readonly LhmProvider _provider = new(NullLog.Instance, watchDisplay: false);

        public string Name => _provider.Name;

        public string Status => _provider.Status;

        public bool IsActive => _provider.IsActive;

        public void Open(HardwareRegistry registry)
        {
            var type = typeof(Computer).Assembly.GetType("LibreHardwareMonitor.Hardware.Memory.DimmMemory")!;
            var dimm = (IHardware)Activator.CreateInstance(
                type, Any, null, new object[] { new DDR5Accessor(bus, 0x50), "Test - DDR5 (#0)", new Identifier("memory", "dimm", "0"), new NoSettings() }, null)!;
            dimm.Update();
            typeof(LhmProvider).GetField("_registry", Any)!.SetValue(_provider, registry);
            typeof(LhmProvider).GetField("_computer", Any)!.SetValue(_provider, new Computer());
            typeof(LhmProvider).GetMethod("BindTop", Any)!.Invoke(_provider, new object[] { dimm, registry });
        }

        public void Update(DateTime nowUtc) => _provider.Update(nowUtc);

        public void Dispose() => _provider.Dispose();
    }

    private sealed class NoSettings : ISettings
    {
        public bool Contains(string name) => false;

        public void SetValue(string name, string value)
        {
        }

        public string GetValue(string name, string value) => value;

        public void Remove(string name)
        {
        }
    }
}

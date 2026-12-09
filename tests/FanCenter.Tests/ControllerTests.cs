using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

public class SmartFanControllerTests
{
    private static ThermalConstraintConfig Constraint(string id, SensorRole role, double target, double critical) => new()
    {
        SensorId = id,
        Role = role,
        Label = id,
        Target = target,
        Critical = critical,
        UseModel = false,
    };

    private static SmartInput Input(double applied, params (ThermalConstraintConfig Config, double? Temperature)[] constraints) => new()
    {
        Dt = 1,
        AppliedDuty = applied,
        MinDuty = 30,
        MaxDuty = 100,
        Ambient = 26,
        Learning = false,
        Constraints = constraints
            .Select(c => new ConstraintInput { Config = c.Config, Name = c.Config.Label!, Temperature = c.Temperature })
            .ToList(),
    };

    [Fact]
    public void FollowingRaisesOutputWithoutWindingDownIntegral()
    {
        // 雙風扇同步：被另一個風扇拉高時輸出跟上，但「低於目標」的誤差不累積到積分，解除後回到原本的需求
        var cpu = Constraint("cpu", SensorRole.CpuTemperature, 85, 98);
        SmartInput Follow(double applied, double follow, double max = 100) => new()
        {
            Dt = 1,
            AppliedDuty = applied,
            MinDuty = 30,
            MaxDuty = max,
            Ambient = 26,
            Learning = false,
            FollowDuty = follow,
            Constraints = new[] { new ConstraintInput { Config = cpu, Name = "cpu", Temperature = 83 } },
        };

        var alone = new SmartFanController("alone", models: null);
        var follower = new SmartFanController("follower", models: null);
        var start = alone.Compute(Follow(50, 0)).OwnDemand;
        Assert.Equal(start, follower.Compute(Follow(50, 0)).OwnDemand, 6);

        var aloneOwn = start;
        SmartOutput? followed = null;
        for (var t = 0; t < 120; t++)
        {
            aloneOwn = alone.Compute(Follow(aloneOwn, 0)).OwnDemand;
            followed = follower.Compute(Follow(90, 90));
        }

        Assert.True(aloneOwn < start - 10, $"沒有跟隨時，略低於目標的溫度會讓需求慢慢降低（{start:0.0} → {aloneOwn:0.0}）");
        Assert.Equal(90, followed!.Demand, 6);
        Assert.True(Math.Abs(followed.OwnDemand - start) < 1, $"跟隨期間自己的需求不應被拉低（{start:0.0} → {followed.OwnDemand:0.0}）");
        Assert.Equal(80, follower.Compute(Follow(90, 90, max: 80)).Demand, 6);
    }

    [Fact]
    public void CoolSystemRunsAtMinimum()
    {
        var hot = Constraint("hot", SensorRole.GpuHotSpotTemperature, 88, 102);
        var controller = new SmartFanController("fan", models: null);
        SmartOutput? output = null;
        for (var t = 0; t < 30; t++)
        {
            output = controller.Compute(Input(30, (hot, 50)));
        }

        Assert.Equal(30, output!.Demand, 6);
        Assert.False(output.Emergency);
        Assert.False(output.Saturated);
    }

    [Fact]
    public void TemperatureAboveTargetRaisesDemandOverTime()
    {
        var hot = Constraint("hot", SensorRole.GpuHotSpotTemperature, 88, 102);
        var controller = new SmartFanController("fan", models: null);
        var first = controller.Compute(Input(50, (hot, 95))).Demand;
        double last = first;
        for (var t = 0; t < 60; t++)
        {
            last = controller.Compute(Input(last, (hot, 95))).Demand;
        }

        Assert.True(first > 50, $"高於目標時需求應立刻高於目前轉速（{first:0.0}）");
        Assert.True(last > first, "持續超標時積分應繼續提高需求");
    }

    [Fact]
    public void CriticalTemperatureMeansFullSpeed()
    {
        var mem = Constraint("mem", SensorRole.GpuMemoryTemperature, 94, 106);
        var controller = new SmartFanController("fan", models: null);
        var output = controller.Compute(Input(40, (mem, 107)));
        Assert.True(output.Emergency);
        Assert.Equal(100, output.Demand, 6);
    }

    [Fact]
    public void HottestConstraintRelativeToItsTargetGoverns()
    {
        var hot = Constraint("hot", SensorRole.GpuHotSpotTemperature, 88, 102);
        var mem = Constraint("mem", SensorRole.GpuMemoryTemperature, 94, 106);
        var controller = new SmartFanController("fan", models: null);
        SmartOutput? output = null;
        for (var t = 0; t < 10; t++)
        {
            // 熱點離目標還遠，記憶體已經超標
            output = controller.Compute(Input(50, (hot, 75), (mem, 98)));
        }

        Assert.Equal("mem", output!.GoverningSensorId);
        Assert.True(output.Demand > 50);
    }

    [Fact]
    public void AllSensorsStaleIsReported()
    {
        var hot = Constraint("hot", SensorRole.GpuHotSpotTemperature, 88, 102);
        var controller = new SmartFanController("fan", models: null);
        var output = controller.Compute(Input(50, (hot, null)));
        Assert.True(output.AllStale);
    }

    [Fact]
    public void DemandStaysWithinLimits()
    {
        var hot = Constraint("hot", SensorRole.GpuHotSpotTemperature, 88, 102);
        var controller = new SmartFanController("fan", models: null);
        var input = new SmartInput
        {
            Dt = 1,
            AppliedDuty = 60,
            MinDuty = 35,
            MaxDuty = 70,
            Learning = false,
            Constraints = new[] { new ConstraintInput { Config = hot, Name = "hot", Temperature = 99 } },
        };
        for (var t = 0; t < 120; t++)
        {
            var output = controller.Compute(input);
            Assert.InRange(output.Demand, 35, 70);
        }
    }
}

public class ConfigTests
{
    [Fact]
    public void JsonRoundTripPreservesEverything()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fancenter-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(dir);
            var config = new AppConfig { PollIntervalMs = 750, AmbientTemperature = 24.5, EnableMsiEcControl = true };
            config.DisabledDevices.Add("gpu:laptop#1");
            var fan = new FanConfig { Mode = FanControlMode.Smart, MinPercent = 25, MaxPercent = 70 };
            fan.Smart.Profile = AcousticProfile.Quiet;
            fan.Smart.HeatLoadAssist = true;
            fan.Smart.RampUpPerSecond = 5;
            fan.Smart.Constraints.Add(new ThermalConstraintConfig
            {
                SensorId = "gpu/memory",
                Role = SensorRole.GpuMemoryTemperature,
                Label = "記憶體接面",
                Target = 96,
                Critical = 106,
                TargetOffset = -2,
                PowerSensorId = "gpu/power",
                LoadSensorId = "gpu/memctl",
            });
            fan.Curve.Points = new List<CurvePoint> { new(30, 20), new(90, 100) };
            config.Fans["gpu/fan/1"] = fan;
            config.PowerLimits["gpu/power-limit"] = new PowerLimitConfig { Mode = PowerLimitMode.Smart, LimitWatts = 330, SmartMinWatts = 240 };
            config.PowerModes["cpu:policy#0/boost"] = "efficient";

            store.Save(config);
            var loaded = new ConfigStore(dir).Load();

            Assert.Equal(750, loaded.PollIntervalMs);
            Assert.Equal(24.5, loaded.AmbientTemperature);
            Assert.True(loaded.EnableMsiEcControl);
            Assert.Equal(new[] { "gpu:laptop#1" }, loaded.DisabledDevices);
            var f = loaded.Fans["gpu/fan/1"];
            Assert.Equal(FanControlMode.Smart, f.Mode);
            Assert.Equal(70, f.MaxPercent);
            Assert.Equal(AcousticProfile.Quiet, f.Smart.Profile);
            Assert.True(f.Smart.HeatLoadAssist);
            Assert.Equal(5, f.Smart.RampUpPerSecond);
            var c = Assert.Single(f.Smart.Constraints);
            Assert.Equal(SensorRole.GpuMemoryTemperature, c.Role);
            Assert.Equal("記憶體接面", c.Label);
            Assert.Equal(-2, c.TargetOffset);
            Assert.Equal("gpu/memctl", c.LoadSensorId);
            Assert.Equal(2, f.Curve.Points.Count);
            Assert.Equal(PowerLimitMode.Smart, loaded.PowerLimits["gpu/power-limit"].Mode);
            Assert.Equal(240, loaded.PowerLimits["gpu/power-limit"].SmartMinWatts);
            Assert.Equal("efficient", loaded.PowerModes["cpu:policy#0/boost"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CorruptConfigFallsBackToDefaultsAndKeepsABackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fancenter-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(dir);
            File.WriteAllText(store.ConfigPath, "{ 這不是 JSON");
            var config = store.Load();
            Assert.Equal(1000, config.PollIntervalMs);
            Assert.True(File.Exists(store.ConfigPath + ".corrupt"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ProfileChangeKeepsUserOffsets()
    {
        var smart = new SmartConfig();
        var c = new ThermalConstraintConfig { SensorId = "hot", Role = SensorRole.GpuHotSpotTemperature };
        smart.Constraints.Add(c);
        ConfigFactory.ApplyProfile(smart, AcousticProfile.Balanced);
        Assert.Equal(88, c.Target);

        ConfigFactory.SetTarget(c, 85, AcousticProfile.Balanced); // 使用者調低 3°C
        ConfigFactory.ApplyProfile(smart, AcousticProfile.Quiet);
        Assert.Equal(89, c.Target); // 安靜 92 − 3
        Assert.Equal(102, c.Critical);
    }
}

public class MsiTests
{
    [Fact]
    public void DecodesFanRpmFromWmiBuffer()
    {
        // Get_Fan(0) 實機讀值：01 00 A8 00 BB → CPU 480000/0xA8, GPU 480000/0xBB
        byte[] buffer = { 0x01, 0x00, 0xA8, 0x00, 0xBB };
        Assert.Equal(2857, FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeRpm(buffer, 0));
        Assert.Equal(2567, FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeRpm(buffer, 1));
    }

    [Fact]
    public void ZeroMeansStoppedAndTinyValuesAreRejected()
    {
        byte[] buffer = { 0x01, 0x00, 0x00, 0x00, 0x10 };
        Assert.Equal(0, FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeRpm(buffer, 0));
        Assert.Null(FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeRpm(buffer, 1)); // 30000 RPM：不合理
    }

    [Fact]
    public void DutyThatContradictsASpinningFanIsUnknown()
    {
        // 本機實測：獨顯休眠時 EC 0x89（GPU 曲線需求）讀 0，GPU 風扇卻以約 2480 RPM 運轉
        Assert.Null(FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeDuty(0, 2487));
        Assert.Equal(0, FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeDuty(0, 0));     // 真的停轉
        Assert.Equal(0, FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeDuty(0, null));  // 轉速未知：照實回報
        Assert.Equal(45, FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeDuty(45, 2474));
        Assert.Null(FanCenter.Core.Hardware.Msi.MsiEcProvider.DecodeDuty(200, 2474));    // 超出 EC 合理範圍
    }
}

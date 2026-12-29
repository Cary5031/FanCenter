using FanCenter.Core.Config;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

public class ExternalPsuTests
{
    private static readonly DateTime T0 = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    private readonly HardwareRegistry _registry = new();
    private readonly Device _gpu;

    public ExternalPsuTests()
    {
        _gpu = _registry.GetOrAdd("gpu:rtx#0", "NVIDIA GeForce RTX 3090", DeviceKind.Gpu);
        for (var i = 0; i < 3; i++)
        {
            AddSensor($"nvapi/input-{i}/power", SensorKind.Power);
            AddSensor($"nvapi/input-{i}/current", SensorKind.Current);
            AddSensor($"nvapi/input-{i}/voltage", SensorKind.Voltage);
        }
    }

    [Fact]
    public void AddsUpRailsAndTakesLowestVoltage()
    {
        var provider = Open(rated: 800);
        SetRails(T0, (62.9, 5.2, 12.13), (135, 11.1, 12.14), (133.3, 11, 12.11));
        provider.Update(T0);

        var psu = Psu();
        Assert.Equal("RTX 3090 · 額定 800 W · 接 UPS", psu.Detail);
        Assert.Equal(331.2, Value(SensorRole.PsuPower)!.Value, 3);
        Assert.Equal(41.4, Value(SensorRole.PsuLoad)!.Value, 3);
        Assert.Equal(27.3, Value(SensorRole.PsuCurrent)!.Value, 3);
        Assert.Equal(12.11, Value(SensorRole.PsuVoltage));
        Assert.Empty(provider.Alerts);
    }

    [Fact]
    public void WithoutRatingThereIsNoLoadPercent()
    {
        Open(rated: null);
        Assert.Null(Psu().FindByRole(SensorRole.PsuLoad));
    }

    [Fact]
    public void StaleOrMissingRailGivesNoTotal()
    {
        var provider = Open(rated: 800);
        SetRails(T0, (60, 5, 12), (120, 10, 12), (120, 10, 12));
        _gpu.Sensors[3].SetValue(null, T0);
        provider.Update(T0);
        Assert.Null(Value(SensorRole.PsuPower));

        // 顯示卡休眠：數值停在舊的
        SetRails(T0, (60, 5, 12), (120, 10, 12), (120, 10, 12));
        provider.Update(T0.AddSeconds(6));
        Assert.Null(Value(SensorRole.PsuPower));
        Assert.Null(Value(SensorRole.PsuVoltage));
    }

    [Fact]
    public void TinyCurrentIsNotUsedForVoltage()
    {
        var provider = Open(rated: 800);
        SetRails(T0, (7, 0.6, 10), (12.2, 1, 12.2), (0.5, 0.05, 9));
        provider.Update(T0);
        Assert.Equal(12.2, Value(SensorRole.PsuVoltage));
    }

    [Fact]
    public void IdleShowsBusiestRailWithoutAlerting()
    {
        var provider = Open(rated: 800);
        for (var t = 0; t <= 20; t++)
        {
            SetRails(T0.AddSeconds(t), (0.6, 0.05, 9), (6.6, 0.6, 11), (0.6, 0.05, 9));
            provider.Update(T0.AddSeconds(t));
        }

        Assert.Equal(11, Value(SensorRole.PsuVoltage));
        Assert.Empty(provider.Alerts);

        SetRails(T0.AddSeconds(21), (0.6, 0.05, 9), (1.2, 0.1, 9), (0.6, 0.05, 9));
        provider.Update(T0.AddSeconds(21));
        Assert.Null(Value(SensorRole.PsuVoltage));
    }

    [Theory]
    [InlineData(11.5, AlertSeverity.Warning, false)]
    [InlineData(11.3, AlertSeverity.Critical, true)]
    public void SustainedLowVoltageAlerts(double volts, AlertSeverity severity, bool notify)
    {
        var provider = Open(rated: 800);
        for (var t = 0; t <= 9; t++)
        {
            SetRails(T0.AddSeconds(t), (60, 5, 12), (120, 10, volts), (120, 10, 12));
            provider.Update(T0.AddSeconds(t));
            Assert.Empty(provider.Alerts);
        }

        SetRails(T0.AddSeconds(10), (60, 5, 12), (120, 10, volts), (120, 10, 12));
        provider.Update(T0.AddSeconds(10));
        var alert = Assert.Single(provider.Alerts).Alert;
        Assert.Equal(severity, alert.Severity);
        Assert.Equal(notify, alert.Notify);

        SetRails(T0.AddSeconds(11), (60, 5, 12), (120, 10, 12), (120, 10, 12));
        provider.Update(T0.AddSeconds(11));
        Assert.Empty(provider.Alerts);
    }

    [Fact]
    public void EstimatesOtherDevicesFromUpsAverage()
    {
        var ups = _registry.GetOrAdd("ups:x#0", "UPS", DeviceKind.Ups);
        var upsPower = new Sensor("ups:x#0/power", "power", SensorKind.Power, ups, "test") { Role = SensorRole.UpsPower };
        ups.Sensors.Add(upsPower);
        var provider = Open(rated: 800);
        var other = ups.FindByRole(SensorRole.UpsOtherPower)!;

        // 顯示卡在 90 與 270 W 之間跳動，UPS 晚一秒才反映；其他設備固定 70 W
        for (var t = 0; t <= 60; t++)
        {
            double Gpu(int s) => s / 5 % 2 == 0 ? 90 : 270;
            var now = T0.AddSeconds(t);
            SetRails(now, (Gpu(t) / 3, 5, 12), (Gpu(t) / 3, 5, 12), (Gpu(t) / 3, 5, 12));
            upsPower.SetValue(70 + (Gpu(Math.Max(0, t - 1)) / 0.9), now);
            provider.Update(now);
            if (t < 15)
            {
                Assert.Null(other.Value);
            }
            else if (t >= 30)
            {
                Assert.InRange(other.Value!.Value, 60, 80);
            }
        }

        upsPower.SetValue(null, T0.AddSeconds(61));
        provider.Update(T0.AddSeconds(61));
        Assert.Null(other.Value);
    }

    [Fact]
    public void OffByDefaultAndNeedsRailReadings()
    {
        var off = new ExternalPsuProvider(NullLog.Instance, new AppConfig());
        off.Open(_registry);
        Assert.False(off.IsActive);

        var empty = new HardwareRegistry();
        empty.GetOrAdd("gpu:amd#0", "AMD Radeon", DeviceKind.Gpu);
        var none = new ExternalPsuProvider(NullLog.Instance, new AppConfig { ExternalPsuEnabled = true });
        none.Open(empty);
        Assert.False(none.IsActive);
        Assert.Single(empty.Devices);
    }

    private ExternalPsuProvider Open(int? rated)
    {
        var provider = new ExternalPsuProvider(NullLog.Instance, new AppConfig { ExternalPsuEnabled = true, ExternalPsuRatedWatts = rated, ExternalPsuOnUps = true });
        provider.Open(_registry);
        Assert.True(provider.IsActive);
        return provider;
    }

    private Device Psu() => _registry.OfKind(DeviceKind.Psu).Single();

    private double? Value(SensorRole role) => Psu().FindByRole(role)!.Value;

    private void AddSensor(string key, SensorKind kind) => _gpu.Sensors.Add(new Sensor($"{_gpu.Id}/{key}", key, kind, _gpu, "test"));

    private void SetRails(DateTime now, params (double Watts, double Amps, double Volts)[] rails)
    {
        for (var i = 0; i < rails.Length; i++)
        {
            _gpu.Sensors[3 * i].SetValue(rails[i].Watts, now);
            _gpu.Sensors[(3 * i) + 1].SetValue(rails[i].Amps, now);
            _gpu.Sensors[(3 * i) + 2].SetValue(rails[i].Volts, now);
        }
    }
}

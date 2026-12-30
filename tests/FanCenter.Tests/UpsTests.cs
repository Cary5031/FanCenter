using System.ComponentModel;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

public class UpsTests
{
    // CyberPower CP1500PFCLCDa 實機的原始值
    [Theory]
    [InlineData(114, 0x00F0D121, 7, 114)]  // 輸入電壓
    [InlineData(272, 0x00F0D121, 6, 27.2)] // 電池電壓
    [InlineData(450, 0x0000D121, 7, 450)]  // 輸出功率
    [InlineData(45, 0, 0, 45)]             // 負載 %
    [InlineData(1275, 0x1001, 0, 1275)]    // 可撐秒數
    [InlineData(272, 0, 15, 27.2)]         // 沒有單位、指數是 4 位元的 −1
    [InlineData(272, 0, -1, 27.2)]
    public void ScalesHidUnits(int raw, uint unit, int exponent, double expected) =>
        Assert.Equal(expected, raw * HidUps.Scale(unit, exponent), 6);

    [Theory]
    [InlineData(0x1A, 0x30, "InputVoltage")]
    [InlineData(0x1C, 0x30, "OutputVoltage")]
    [InlineData(0x24, 0x30, "BatteryVoltage")]
    [InlineData(0x12, 0x30, "BatteryVoltage")]
    [InlineData(0x1C, 0x35, "LoadPercent")]
    [InlineData(0x1C, 0x34, "ActivePower")]
    [InlineData(0x1C, 0x44, "RatedPower")]
    [InlineData(0x1A, 0x40, null)] // 額定電壓不是實際電壓
    [InlineData(0x1C, 0x53, "LowTransfer")]
    [InlineData(0x1C, 0x54, "HighTransfer")]
    [InlineData(0x1C, 0x57, null)] // 關機延遲：用不到
    [InlineData(0x1C, 0x33, null)] // 視在功率
    public void ClassifiesPowerValuesByCollection(int link, int usage, string? expected) =>
        Assert.Equal(expected, HidUps.Classify(HidUps.PowerPage, (ushort)link, HidUps.PowerPage, (ushort)usage)?.ToString());

    [Fact]
    public void PublishesReadingsWithRoles()
    {
        var (provider, device) = Open(new FakeUps());
        using var owner = provider;

        Assert.Equal(DeviceKind.Ups, device.Kind);
        Assert.Equal("USB · 額定 1000 W", device.Detail);
        Assert.Equal(45, device.FindByRole(SensorRole.UpsLoad)!.Value);
        Assert.Equal(450, device.FindByRole(SensorRole.UpsPower)!.Value);
        Assert.Equal(114, device.FindByRole(SensorRole.UpsInputVoltage)!.Value);
        Assert.Equal(115, device.FindByRole(SensorRole.UpsOutputVoltage)!.Value);
        Assert.Equal(27.2, device.FindByRole(SensorRole.UpsBatteryVoltage)!.Value);
        Assert.Equal(20, device.FindByRole(SensorRole.UpsRuntime)!.Value);
        Assert.Equal(1, device.FindByRole(SensorRole.UpsAcPresent)!.Value);
        Assert.Empty(device.Fans);
    }

    [Fact]
    public void MissingValuesHaveNoSensor()
    {
        var (provider, device) = Open(new FakeUps { Reading = new UpsReading { InputVoltage = 230 } });
        using var owner = provider;

        Assert.Equal(SensorRole.UpsInputVoltage, Assert.Single(device.Sensors).Role);
    }

    [Fact]
    public void NoUpsOrNothingUsefulStaysInactive()
    {
        var registry = new HardwareRegistry();
        using var none = new UpsProvider(NullLog.Instance, () => null);
        none.Open(registry);
        var fake = new FakeUps { Reading = new UpsReading { ChargePercent = 100 } };
        using var empty = new UpsProvider(NullLog.Instance, () => fake);
        empty.Open(registry);
        using var broken = new UpsProvider(NullLog.Instance, () => new FakeUps { Broken = true });
        broken.Open(registry);

        Assert.False(none.IsActive);
        Assert.False(empty.IsActive);
        Assert.False(broken.IsActive);
        Assert.True(fake.Disposed);
        Assert.Empty(registry.Devices);
    }

    [Fact]
    public void LostUpsClearsStaleValuesThenRecovers()
    {
        var first = new FakeUps();
        var second = new FakeUps { Reading = new UpsReading { InputVoltage = 110, LoadPercent = 20 } };
        var queue = new Queue<IUpsDevice?>(new IUpsDevice?[] { first, null, second });
        var registry = new HardwareRegistry();
        using var provider = new UpsProvider(NullLog.Instance, () => queue.Dequeue());
        provider.Open(registry);
        var load = Assert.Single(registry.Devices).FindByRole(SensorRole.UpsLoad)!;
        var now = DateTime.UtcNow;

        first.Broken = true;
        provider.Poll(now.AddSeconds(2));
        Assert.True(first.Disposed);
        Assert.Contains("讀不到 UPS", provider.Status);

        // 短暫漏讀時保留最近的值，超過時限才清掉
        provider.Update(now.AddSeconds(3));
        Assert.Equal(45, load.Value);
        provider.Update(now + UpsProvider.MaxAge + TimeSpan.FromSeconds(2));
        Assert.Null(load.Value);

        provider.Poll(now.AddSeconds(12)); // 還沒接回
        provider.Poll(now.AddSeconds(14));
        provider.Update(now.AddSeconds(14));
        Assert.Equal(20, load.Value);
        Assert.DoesNotContain("讀不到", provider.Status);
    }

    private static (UpsProvider Provider, Device Device) Open(FakeUps ups)
    {
        var registry = new HardwareRegistry();
        var provider = new UpsProvider(NullLog.Instance, () => ups);
        provider.Open(registry);
        return (provider, Assert.Single(registry.Devices));
    }

    private sealed class FakeUps : IUpsDevice
    {
        public string Name => "CP1500PFCLCDa TW";

        public bool Broken { get; set; }

        public bool Disposed { get; private set; }

        public UpsReading Reading { get; init; } = new()
        {
            InputVoltage = 114,
            OutputVoltage = 115,
            BatteryVoltage = 27.2,
            LoadPercent = 45,
            ActivePower = 450,
            RatedPower = 1000,
            ChargePercent = 100,
            RuntimeSeconds = 1200,
            AcPresent = true,
        };

        public UpsReading Read() => Broken ? throw new Win32Exception(1167) : Reading;

        public void Dispose() => Disposed = true;
    }
}

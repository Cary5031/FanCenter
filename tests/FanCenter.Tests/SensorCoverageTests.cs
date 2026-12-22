using FanCenter.Core.Hardware.Lhm;
using FanCenter.Core.Hardware.Windows;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

public class SensorCoverageTests
{
    [Fact]
    public void DuplicateLhmIndexesGetDistinctIds()
    {
        var gpu = new Device("gpu:rtx#0", "RTX", DeviceKind.Gpu);
        var first = LhmProvider.UniqueSensorId(gpu, "gpu:rtx#0/load/3", "GPU Bus");
        Assert.Equal("gpu:rtx#0/load/3", first);
        gpu.Sensors.Add(new Sensor(first, "GPU Bus", SensorKind.Load, gpu, "test"));

        // 後綁定的重複索引加上名稱；已被設定檔參照的第一個識別碼不變
        var second = LhmProvider.UniqueSensorId(gpu, "gpu:rtx#0/load/3", "GPU Memory");
        Assert.Equal("gpu:rtx#0/load/3-gpu-memory", second);
        gpu.Sensors.Add(new Sensor(second, "GPU Memory", SensorKind.Load, gpu, "test"));

        Assert.Equal("gpu:rtx#0/load/3-gpu-memory-2", LhmProvider.UniqueSensorId(gpu, "gpu:rtx#0/load/3", "GPU Memory"));
        Assert.Equal("gpu:rtx#0/load/4", LhmProvider.UniqueSensorId(gpu, "gpu:rtx#0/load/4", "GPU Board"));
    }

    [Theory]
    [InlineData("GPU Memory", true)]
    [InlineData("GPU Memory Free", true)]
    [InlineData("GPU Memory Used", true)]
    [InlineData("GPU Memory Total", true)]
    [InlineData("GPU Memory Controller", false)]
    [InlineData("GPU Memory Junction", false)]
    [InlineData("D3D Dedicated Memory Used", false)]
    public void OnlyLhmNvidiaMemoryTotalsAreReplacedByNvml(string name, bool replaced) =>
        Assert.Equal(replaced, LhmProvider.IsNvidiaMemoryTotal(name));

    // 專用記憶體只認驅動回報的 GPU Memory（D3D 統計不給角色，一張卡只留一個來源）；共用記憶體只有 D3D 統計
    [Theory]
    [InlineData("GPU Memory Used", SensorRole.GpuMemoryUsed)]
    [InlineData("GPU Memory Total", SensorRole.GpuMemoryTotal)]
    [InlineData(" gpu memory used ", SensorRole.GpuMemoryUsed)]
    [InlineData("D3D Shared Memory Used", SensorRole.GpuSharedMemoryUsed)]
    [InlineData("D3D Shared Memory Total", SensorRole.GpuSharedMemoryTotal)]
    [InlineData("GPU Memory Free", SensorRole.None)]
    [InlineData("GPU Memory", SensorRole.None)]
    [InlineData("D3D Dedicated Memory Used", SensorRole.None)]
    [InlineData("D3D Dedicated Memory Total", SensorRole.None)]
    [InlineData("D3D Shared Memory Free", SensorRole.None)]
    public void GpuMemoryRolesUseOneSourcePerCard(string name, SensorRole role) =>
        Assert.Equal(role, LhmProvider.GpuMemoryRole(name)?.Role ?? SensorRole.None);

    [Fact]
    public void EverySensorRoleHasADisplayName()
    {
        foreach (var role in Enum.GetValues<SensorRole>().Where(r => r != SensorRole.None))
        {
            Assert.False(string.IsNullOrWhiteSpace(SensorRoleNames.Of(role)), $"{role} 沒有顯示名稱");
        }
    }

    [Fact]
    public void NetworkInterfaceGuidIsReadFromLhmIdentifier()
    {
        Assert.Equal(Guid.Parse("F7C46F12-BDD2-4F3D-AA40-07821EB5FF07"), LhmProvider.NicGuid("/nic/%7BF7C46F12-BDD2-4F3D-AA40-07821EB5FF07%7D"));
        Assert.Equal(Guid.Parse("F7C46F12-BDD2-4F3D-AA40-07821EB5FF07"), LhmProvider.NicGuid("/nic/{F7C46F12-BDD2-4F3D-AA40-07821EB5FF07}"));
        Assert.Null(LhmProvider.NicGuid("/ram"));
        Assert.Null(LhmProvider.NicGuid("/nic/%7Bnot-a-guid%7D"));
    }

    [Theory]
    [InlineData(@"PCI\VEN_8086&DEV_15FB&SUBSYS_15A21462&REV_20\3&11583659&0&FE", false)]
    [InlineData(@"PCI\VEN_8086&DEV_272B&SUBSYS_11141A56&REV_1A\4&2C7F2B8E&0&00E8", false)]
    [InlineData(@"USB\VID_0BDA&PID_8153\000001", false)]
    [InlineData(@"BTH\MS_BTHPAN\6&2B6B8A8&0&2", true)]
    [InlineData(@"ROOT\NET\0000", true)]
    [InlineData(@"SWD\MSRRAS\MS_NDISWANIP", true)]
    [InlineData(null, true)]
    public void BluetoothAndSoftwareAdaptersAreNotPhysicalNics(string? pnpDeviceId, bool isVirtual) =>
        Assert.Equal(isVirtual, PhysicalNetworkAdapters.IsVirtual(pnpDeviceId));

    [Theory]
    [InlineData(@"\_TZ.THRM", "THRM")]
    [InlineData(@"\_tz.thrm", "THRM")]
    [InlineData(@"\_SB.PC00.TZ00", "TZ00")]
    [InlineData("TZ01", "TZ01")]
    public void ThermalZoneLabelDropsAcpiNamespace(string instance, string label) =>
        Assert.Equal(label, AcpiThermalZoneProvider.ZoneLabel(instance));

    [Fact]
    public void ThermalZoneReadingsConvertFromKelvin()
    {
        Assert.Equal(76.85, AcpiThermalZoneProvider.ToCelsius(3500, 10)!.Value, 6);
        Assert.Equal(76.85, AcpiThermalZoneProvider.ToCelsius(350, 1)!.Value, 6);

        // 未實作的熱區常回報 0 K 或極端值
        Assert.Null(AcpiThermalZoneProvider.ToCelsius(0, 10));
        Assert.Null(AcpiThermalZoneProvider.ToCelsius(5000, 10));
    }
}

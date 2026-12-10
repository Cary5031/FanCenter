using FanCenter.Core.Hardware.Windows;

namespace FanCenter.Tests;

public class StorageListingTests
{
    // ───────────── 哪些匯流排要列出（STORAGE_BUS_TYPE） ─────────────

    [Theory]
    [InlineData(1)]  // SCSI
    [InlineData(3)]  // ATA
    [InlineData(7)]  // USB 外接磁碟
    [InlineData(8)]  // RAID
    [InlineData(10)] // SAS
    [InlineData(11)] // SATA
    [InlineData(17)] // NVMe
    [InlineData(18)] // SCM
    public void ListsPhysicalDiskBuses(int bus)
    {
        Assert.True(NvmeStorageProvider.IsListedBus(bus));
    }

    [Theory]
    [InlineData(0)]  // 未知
    [InlineData(14)] // 虛擬磁碟
    [InlineData(15)] // 檔案型虛擬磁碟
    [InlineData(16)] // 儲存空間（Storage Spaces）
    public void SkipsVirtualDisksAndStorageSpaces(int bus)
    {
        Assert.False(NvmeStorageProvider.IsListedBus(bus));
    }

    [Theory]
    [InlineData(7, "USB")]
    [InlineData(11, "SATA")]
    [InlineData(99, "匯流排 99")]
    public void NamesBuses(int bus, string name)
    {
        Assert.Equal(name, NvmeStorageProvider.BusName(bus));
    }

    // ───────────── 來源狀態文字 ─────────────

    [Fact]
    public void StatusMarksDisksWithoutTemperature()
    {
        // Dell OptiPlex Micro 7010 的三個磁碟：SATA SSD 與 USB 外接盒都不回報溫度
        var status = NvmeStorageProvider.DescribeDisks(new[]
        {
            ("PLEXTOR PX-256M6Pro", false, false),
            ("2500 Micron 2048GB", true, true),
            ("Realtek RTL9210B-CG", false, false),
        });

        Assert.Equal("3 個磁碟（PLEXTOR PX-256M6Pro，讀不到溫度、2500 Micron 2048GB、Realtek RTL9210B-CG，讀不到溫度），唯讀查詢", status);
    }

    [Fact]
    public void StatusKeepsTemperatureOnlyNote()
    {
        var status = NvmeStorageProvider.DescribeDisks(new[] { ("Samsung SSD 870 EVO", false, true) });

        Assert.Equal("1 個磁碟（Samsung SSD 870 EVO，只有溫度），唯讀查詢", status);
    }

    [Fact]
    public void StatusWithoutDisks()
    {
        Assert.Equal("找不到磁碟", NvmeStorageProvider.DescribeDisks(Array.Empty<(string, bool, bool)>()));
    }
}

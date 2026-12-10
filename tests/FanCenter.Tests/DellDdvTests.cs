using FanCenter.Core.Diagnostics;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Dell;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

public class DellDdvTests
{
    // ───────────── FanSensorInformation 的資料解析 ─────────────

    [Fact]
    public void ParsesRealOptiPlexBuffer()
    {
        // Dell OptiPlex Micro 7010（BIOS 1.38.0）實際讀到的資料：一個 CPU 風扇，0x084B = 2123 RPM
        var entries = DellDdvProvider.ParseFanEntries(4, new byte[] { 0x00, 0x4B, 0x08, 0xFF });

        var fan = Assert.Single(entries!);
        Assert.Equal(0x00, fan.Type);
        Assert.Equal(2123, fan.Rpm);
        Assert.Equal("CPU 風扇", Assert.Single(DellDdvProvider.FanNames(new byte[] { fan.Type })));
    }

    [Fact]
    public void ParsesSeveralFansInOrder()
    {
        var entries = DellDdvProvider.ParseFanEntries(7, new byte[] { 0x00, 0x4B, 0x08, 0x01, 0x10, 0x27, 0xFF });

        Assert.Equal(new[] { new DellDdvFanEntry(0x00, 2123), new DellDdvFanEntry(0x01, 10000) }, entries);
    }

    [Fact]
    public void TerminatorAloneMeansNoFans()
    {
        var entries = DellDdvProvider.ParseFanEntries(1, new byte[] { 0xFF });

        Assert.NotNull(entries);
        Assert.Empty(entries);
    }

    [Fact]
    public void IgnoresBytesAfterDeclaredSize()
    {
        var entries = DellDdvProvider.ParseFanEntries(4, new byte[] { 0x00, 0x4B, 0x08, 0xFF, 0x12, 0x34 });

        Assert.Equal(2123, Assert.Single(entries!).Rpm);
    }

    [Theory]
    [InlineData(3u, new byte[] { 0x00, 0x4B, 0x08 })]                   // 缺結尾
    [InlineData(4u, new byte[] { 0x00, 0x4B, 0x08, 0x00 })]             // 最後一個位元組不是 0xFF
    [InlineData(5u, new byte[] { 0x00, 0x4B, 0x08, 0xFF, 0xFF })]       // 長度不是「3 的倍數加 1」
    [InlineData(2u, new byte[] { 0x00, 0xFF })]                         // 長度不是「3 的倍數加 1」
    [InlineData(0u, new byte[] { 0xFF })]                               // 宣告長度 0（沒有資料）
    [InlineData(4u, new byte[] { 0x00, 0x4B, 0xFF })]                   // 宣告長度超過實際資料
    public void RejectsMalformedBuffers(uint rawSize, byte[] rawData) =>
        Assert.Null(DellDdvProvider.ParseFanEntries(rawSize, rawData));

    [Fact]
    public void RejectsMissingData() => Assert.Null(DellDdvProvider.ParseFanEntries(4, null));

    // ───────────── 風扇名稱 ─────────────

    [Theory]
    [InlineData((byte)0x00, "CPU 風扇")]
    [InlineData((byte)0x01, "系統風扇")]
    [InlineData((byte)0x02, "顯示卡風扇")]
    [InlineData((byte)0x07, "硬碟風扇")]
    [InlineData((byte)0x11, "擴充座系統風扇")]
    [InlineData((byte)0x14, "擴充座晶片組風扇")]
    [InlineData((byte)0x08, "風扇（類型 0x08）")]
    [InlineData((byte)0x10, "風扇（類型 0x10）")]
    [InlineData((byte)0xFE, "風扇（類型 0xFE）")]
    public void NamesFanTypes(byte type, string name) => Assert.Equal(name, DellDdvProvider.FanLabel(type));

    [Fact]
    public void NumbersFansThatShareAName()
    {
        var names = DellDdvProvider.FanNames(new byte[] { 0x01, 0x00, 0x01 });

        Assert.Equal(new[] { "系統風扇 1", "CPU 風扇", "系統風扇 2" }, names);
    }

    // ───────────── provider 流程（假的 DDV） ─────────────

    [Fact]
    public void RegistersReadOnlyFanOnExistingMotherboard()
    {
        var (provider, ddv, board, _) = OpenOnBoard();

        Assert.True(provider.IsActive);
        Assert.Equal("1 個風扇（CPU 風扇），介面版本 3，唯讀", provider.Status);
        var fan = Assert.Single(board.Fans);
        Assert.Equal("CPU 風扇", fan.Name);
        Assert.False(fan.CanControl);
        Assert.Equal(DellDdvProvider.ReadOnlyText, fan.ReadOnlyReason);
        Assert.Throws<HardwareException>(() => fan.SetPercent(50));
        var rpm = Assert.Single(board.Sensors);
        Assert.Same(rpm, fan.RpmSensor);
        Assert.Equal(SensorKind.Fan, rpm.Kind);
        Assert.Equal(2123, rpm.Value);
        Assert.False(ddv.Disposed);
    }

    [Fact]
    public void CreatesMotherboardWhenNoneExists()
    {
        var registry = new HardwareRegistry();
        var provider = new DellDdvProvider(NullLog.Instance, () => new FakeDdv());

        provider.Open(registry);

        var board = Assert.Single(registry.Devices);
        Assert.Equal(DeviceKind.Motherboard, board.Kind);
        Assert.Single(board.Fans);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(4u)]
    public void UnsupportedVersionIsNotActive(uint version)
    {
        var registry = new HardwareRegistry();
        var ddv = new FakeDdv { Version = version };
        var provider = new DellDdvProvider(NullLog.Instance, () => ddv);

        provider.Open(registry);

        Assert.False(provider.IsActive);
        Assert.Contains($"版本 {version}", provider.Status);
        Assert.Empty(registry.Devices);
        Assert.Equal(0, ddv.FanReads);
        Assert.True(ddv.Disposed);
    }

    [Fact]
    public void NoFansIsNotActive()
    {
        var registry = new HardwareRegistry();
        var ddv = new FakeDdv { Data = new byte[] { 0xFF } };
        var provider = new DellDdvProvider(NullLog.Instance, () => ddv);

        provider.Open(registry);

        Assert.False(provider.IsActive);
        Assert.Contains("沒有回報風扇", provider.Status);
        Assert.Empty(registry.Devices);
        Assert.True(ddv.Disposed);
    }

    [Fact]
    public void ReadFailureWhileOpeningIsNotActive()
    {
        var registry = new HardwareRegistry();
        var ddv = new FakeDdv { Failure = new HardwareException("模擬 WMI 呼叫失敗") };
        var provider = new DellDdvProvider(NullLog.Instance, () => ddv);

        provider.Open(registry);

        Assert.False(provider.IsActive);
        Assert.Contains("模擬 WMI 呼叫失敗", provider.Status);
        Assert.Empty(registry.Devices);
        Assert.True(ddv.Disposed);
    }

    [Fact]
    public void ReadsAtMostEveryTwoSeconds()
    {
        var (provider, ddv, board, opened) = OpenOnBoard();
        Assert.Equal(1, ddv.FanReads); // Open 時讀一次

        provider.Update(opened.AddSeconds(1.5));
        Assert.Equal(1, ddv.FanReads);

        ddv.Data = new byte[] { 0x00, 0x48, 0x07, 0xFF }; // 1864 RPM
        provider.Update(opened.AddSeconds(5));
        Assert.Equal(2, ddv.FanReads);
        Assert.Equal(1864, board.Sensors[0].Value);

        provider.Update(opened.AddSeconds(6));
        Assert.Equal(2, ddv.FanReads);
        provider.Update(opened.AddSeconds(7));
        Assert.Equal(3, ddv.FanReads);
    }

    [Fact]
    public void SkipsReadingWhileDevicePollingIsOff()
    {
        var (provider, ddv, board, opened) = OpenOnBoard();

        board.PollingEnabled = false;
        provider.Update(opened.AddSeconds(5));
        provider.Update(opened.AddSeconds(10));
        Assert.Equal(1, ddv.FanReads);

        // 恢復讀取後立刻讀，不必再等 2 秒
        board.PollingEnabled = true;
        provider.Update(opened.AddSeconds(11));
        Assert.Equal(2, ddv.FanReads);
    }

    [Fact]
    public void MalformedDataClearsRpm()
    {
        var (provider, ddv, board, opened) = OpenOnBoard();
        var rpm = board.Sensors[0];

        ddv.Data = new byte[] { 0x00, 0x4B, 0x08 }; // 缺結尾
        Assert.Throws<HardwareException>(() => provider.Update(opened.AddSeconds(5)));
        Assert.Null(rpm.Value);

        ddv.Data = new byte[] { 0x00, 0x48, 0x07, 0xFF };
        provider.Update(opened.AddSeconds(10));
        Assert.Equal(1864, rpm.Value);
    }

    [Fact]
    public void FailuresThroughHubClearRpmWithoutThrowing()
    {
        // 和實際執行一樣經過 HardwareHub：provider 的例外由 hub 記錄，不會往外丟
        var ddv = new FakeDdv();
        using var hub = new HardwareHub(new IHardwareProvider[] { new DellDdvProvider(NullLog.Instance, () => ddv) }, NullLog.Instance);
        var opened = DateTime.UtcNow;
        hub.Open();
        var rpm = Assert.Single(hub.Sensors);
        Assert.Equal(2123, rpm.Value);

        ddv.Failure = new HardwareException("模擬 WMI 呼叫失敗");
        hub.Update(opened.AddSeconds(5));
        Assert.Null(rpm.Value);

        ddv.Failure = null;
        hub.Update(opened.AddSeconds(10));
        Assert.Equal(2123, rpm.Value);

        ddv.Data = new byte[] { 0x00, 0x4B, 0x08, 0x00 }; // 結尾不是 0xFF
        hub.Update(opened.AddSeconds(15));
        Assert.Null(rpm.Value);
    }

    [Fact]
    public void FansMissingFromLaterReadsHaveNoData()
    {
        var (provider, ddv, board, opened) = OpenOnBoard(new FakeDdv { Data = new byte[] { 0x00, 0x4B, 0x08, 0x01, 0x10, 0x27, 0xFF } });
        Assert.Equal(new[] { "CPU 風扇", "系統風扇" }, board.Fans.Select(f => f.Name));

        ddv.Data = new byte[] { 0x00, 0x48, 0x07, 0xFF };
        provider.Update(opened.AddSeconds(5));

        Assert.Equal(1864, board.Fans[0].RpmSensor!.Value);
        Assert.Null(board.Fans[1].RpmSensor!.Value);
    }

    /// <summary>建立已有主機板裝置（像 LHM 建立的「Dell 0KYWH7」）的登錄表，再開啟 provider。</summary>
    private static (DellDdvProvider Provider, FakeDdv Ddv, Device Board, DateTime Opened) OpenOnBoard(FakeDdv? fake = null)
    {
        var registry = new HardwareRegistry();
        var board = registry.GetOrAdd("mb:dell-0kywh7", "Dell 0KYWH7", DeviceKind.Motherboard);
        var ddv = fake ?? new FakeDdv();
        var provider = new DellDdvProvider(NullLog.Instance, () => ddv);
        var opened = DateTime.UtcNow;
        provider.Open(registry);
        Assert.Single(registry.Devices); // 掛在既有的主機板上，沒有另外建立裝置
        return (provider, ddv, board, opened);
    }
}

/// <summary>假的 Dell DDV 介面：預設是 OptiPlex Micro 7010 實際讀到的資料（介面版本 3、一個 CPU 風扇 2123 RPM）。</summary>
internal sealed class FakeDdv : IDellDdv
{
    public uint Version { get; set; } = 3;

    public byte[] Data { get; set; } = { 0x00, 0x4B, 0x08, 0xFF };

    /// <summary>有值時，兩個方法都丟出這個例外（模擬 WMI 呼叫失敗）。</summary>
    public Exception? Failure { get; set; }

    public int FanReads { get; private set; }

    public bool Disposed { get; private set; }

    public uint ReadVersion() => Failure is null ? Version : throw Failure;

    public (uint RawSize, byte[] RawData) ReadFanSensors()
    {
        FanReads++;
        return Failure is null ? ((uint)Data.Length, Data) : throw Failure;
    }

    public void Dispose() => Disposed = true;
}

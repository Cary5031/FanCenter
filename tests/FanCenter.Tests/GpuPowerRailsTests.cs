using FanCenter.Core.Hardware.Nvidia;

namespace FanCenter.Tests;

public class GpuPowerRailsTests
{
    // RTX 3090 Founders Edition（驅動 621 系列）實測的電源政策項目定義：
    // 項目編號 → 類型、通道、單位、最低、預設、最高上限（mW 或 mA）
    private static readonly (int Domain, int Type, int Channel, int Unit, int Min, int Default, int Max)[] Rtx3090Info =
    [
        (0, 14, 11, 0, 20000, 5001000, 5001000),
        (1, 3, 12, 0, 1, 1001000, 1001000),     // 類型 3 但不設限：核心晶片合計，不是供電輸入
        (2, 0, 0, 0, 100000, 350000, 400000),   // 板卡總功耗（和 NVML 的 100–400 W、預設 350 W 一致）
        (3, 13, 1, 0, 1, 5001000, 5001000),
        (4, 13, 2, 0, 1, 5001000, 5001000),
        (5, 3, 4, 0, 1000, 66000, 78000),       // PCIe 插槽功耗
        (6, 3, 5, 0, 1000, 150000, 175000),     // 8-pin #1 功耗
        (7, 3, 6, 0, 1000, 150000, 175000),     // 8-pin #2 功耗
        (8, 4, 4, 1, 1000, 11350, 12500),       // PCIe 插槽電流
        (9, 4, 5, 1, 1000, 17000, 19200),       // 8-pin #1 電流
        (10, 4, 6, 1, 1000, 17000, 19200),      // 8-pin #2 電流
        (12, 14, 17, 1, 1000, 5001000, 5001000),
        (13, 13, 19, 1, 1, 243000, 270000),
        (16, 4, 18, 0, 10000, 93750, 107800),   // 類型 4 但單位是功耗：不是供電輸入電流
        (17, 4, 18, 0, 1, 75000, 86250),
        (18, 13, 20, 1, 1, 145800, 162000),
        (32, 0, 0, 0, 0, 0, 0),                 // 遮罩有標示，但紀錄全是 0
    ];

    // 同一次量測（GPU 閒置）：項目編號 → 數值（mW 或 mA）
    private static readonly (int Domain, int Value)[] Rtx3090Measurement =
    [
        (2, 105820), (5, 19427), (6, 42466), (7, 43927), (8, 1583), (9, 3463), (10, 3586),
    ];

    private static byte[] BuildInfo(GpuPowerRails.Layout layout, IEnumerable<(int Domain, int Type, int Channel, int Unit, int Min, int Default, int Max)> records)
    {
        var buffer = new byte[layout.InfoBufferSize];
        foreach (var r in records)
        {
            buffer[GpuPowerRails.MaskOffset + (r.Domain >> 3)] |= (byte)(1 << (r.Domain & 7));
            var o = layout.InfoOffset(r.Domain);
            var fields = new[] { r.Type, r.Channel, r.Unit, r.Min, r.Default, r.Max };
            for (var i = 0; i < fields.Length; i++)
            {
                BitConverter.GetBytes(fields[i]).CopyTo(buffer, o + (4 * i));
            }
        }

        return buffer;
    }

    private static List<PowerPolicy> Policies(params (int Domain, int Type, int Channel, int Unit, int Default, int Max)[] items) =>
        items.Select(p => new PowerPolicy(p.Domain, p.Type, p.Channel, p.Unit, p.Default, p.Max)).ToList();

    // ───────────── 解析與判斷（RTX 3090 實測資料） ─────────────

    [Fact]
    public void ParsesEveryDomainMarkedInTheMask()
    {
        var layout = GpuPowerRails.Layouts[0];
        var policies = GpuPowerRails.ParseInfo(BuildInfo(layout, Rtx3090Info), layout);

        Assert.Equal(Rtx3090Info.Select(r => r.Domain), policies.Select(p => p.Domain));
        var slot = policies.Single(p => p.Domain == 5);
        Assert.Equal(new PowerPolicy(5, 3, 4, 0, 66000, 78000), slot);
    }

    [Fact]
    public void NewerLayoutUsesItsOwnRecordPositions()
    {
        var layout = GpuPowerRails.Layouts[1];
        var policies = GpuPowerRails.ParseInfo(BuildInfo(layout, Rtx3090Info), layout);

        Assert.Equal(new PowerPolicy(7, 3, 6, 0, 150000, 175000), policies.Single(p => p.Domain == 7));
    }

    [Fact]
    public void Rtx3090HasPcieSlotAndTwoEightPinInputs()
    {
        var layout = GpuPowerRails.Layouts[0];
        var (board, rails) = GpuPowerRails.Classify(GpuPowerRails.ParseInfo(BuildInfo(layout, Rtx3090Info), layout));

        Assert.Equal(2, board);
        Assert.Equal(
            new[]
            {
                new PowerRail("PCIe 插槽", 4, 5, 8, 66),
                new PowerRail("8-pin #1", 5, 6, 9, 150),
                new PowerRail("8-pin #2", 6, 7, 10, 150),
            },
            rails);
    }

    [Fact]
    public void ReadsMeasurementsAtTheRecordPositions()
    {
        var layout = GpuPowerRails.Layouts[0];
        var buffer = new byte[layout.MeasurementBufferSize(10)];
        foreach (var (domain, value) in Rtx3090Measurement)
        {
            BitConverter.GetBytes(value).CopyTo(buffer, layout.MeasurementOffset(domain) + 8);
        }

        Assert.Equal(19427, GpuPowerRails.ReadMeasurement(buffer, layout, 5));
        Assert.Equal(3586, GpuPowerRails.ReadMeasurement(buffer, layout, 10));
    }

    [Fact]
    public void Rtx3090InputsAddUpToBoardPower()
    {
        // 19.427 + 42.466 + 43.927 = 105.820 W，和板卡總功耗完全相同
        var values = Rtx3090Measurement.ToDictionary(m => m.Domain, m => m.Value / 1000.0);
        Assert.True(GpuPowerRails.IsConsistent(values[2], new[] { values[5], values[6], values[7] }));
        Assert.Equal(12.27, GpuPowerRails.Voltage(values[5], values[8])!.Value, 2);
        Assert.Equal(12.26, GpuPowerRails.Voltage(values[6], values[9])!.Value, 2);
    }

    // ───────────── 判斷規則 ─────────────

    [Theory]
    [InlineData(66, "PCIe 插槽")]
    [InlineData(75, "6-pin")]
    [InlineData(150, "8-pin")]
    [InlineData(300, "16-pin")]
    [InlineData(600, "16-pin")]
    [InlineData(200, "供電輸入")]
    public void ConnectorKindFollowsTheDefaultLimit(double watts, string kind)
    {
        Assert.Equal(kind, GpuPowerRails.ConnectorKind(watts));
    }

    [Fact]
    public void NumbersOnlyConnectorsThatAppearMoreThanOnce()
    {
        var (_, rails) = GpuPowerRails.Classify(Policies(
            (0, 0, 0, 0, 450000, 500000),
            (1, 3, 1, 0, 66000, 78000),
            (2, 3, 2, 0, 75000, 90000),
            (3, 3, 3, 0, 75000, 90000),
            (4, 3, 4, 0, 150000, 175000)));

        Assert.Equal(new[] { "PCIe 插槽", "6-pin #1", "6-pin #2", "8-pin" }, rails.Select(r => r.Name));
    }

    [Fact]
    public void InputWithoutMatchingCurrentHasNoCurrentDomain()
    {
        var (_, rails) = GpuPowerRails.Classify(Policies(
            (0, 0, 0, 0, 350000, 400000),
            (1, 3, 4, 0, 66000, 78000),
            (2, 4, 5, 1, 17000, 19200)));   // 電流在別的通道

        Assert.Null(Assert.Single(rails).CurrentDomain);
    }

    [Fact]
    public void DuplicateChannelKeepsTheFirstPowerDomain()
    {
        var (_, rails) = GpuPowerRails.Classify(Policies(
            (0, 0, 0, 0, 350000, 400000),
            (5, 3, 4, 0, 66000, 78000),
            (9, 3, 4, 0, 70000, 80000)));

        Assert.Equal(5, Assert.Single(rails).PowerDomain);
    }

    [Fact]
    public void WithoutBoardPowerThereIsNothingToCheckAgainst()
    {
        var (board, rails) = GpuPowerRails.Classify(Policies((5, 3, 4, 0, 66000, 78000)));

        Assert.Null(board);
        Assert.Single(rails);
    }

    // ───────────── 加總檢查與電壓 ─────────────

    [Fact]
    public void MissingInputFailsTheSumCheck()
    {
        // 少了 PCIe 插槽的 19.4 W，超過容許的 10%（10.6 W）
        Assert.False(GpuPowerRails.IsConsistent(105.82, new[] { 42.47, 43.93 }));
    }

    [Fact]
    public void SmallBoardPowerAllowsAtLeastFiveWatts()
    {
        Assert.True(GpuPowerRails.IsConsistent(20, new[] { 12.0, 12.0 }));
        Assert.False(GpuPowerRails.IsConsistent(20, new[] { 13.0, 13.0 }));
    }

    [Fact]
    public void SumCheckNeedsBoardPowerAndInputs()
    {
        Assert.False(GpuPowerRails.IsConsistent(0, new[] { 1.0 }));
        Assert.False(GpuPowerRails.IsConsistent(100, Array.Empty<double>()));
    }

    [Theory]
    [InlineData(1.0, 0.01)]   // 電流太小
    [InlineData(null, 1.0)]
    [InlineData(10.0, null)]
    public void VoltageNeedsMeaningfulPowerAndCurrent(double? watts, double? amps)
    {
        Assert.Null(GpuPowerRails.Voltage(watts, amps));
    }

    // ───────────── NVML 來源的輔助方法 ─────────────

    [Theory]
    [InlineData("00000000:04:00.0", 4u)]
    [InlineData("0000:0A:00.0", 10u)]
    public void ParsesBusNumberFromNvmlPciAddress(string busId, uint bus)
    {
        Assert.Equal(bus, NvmlProvider.PciBus(busId));
    }

    [Fact]
    public void UnknownPciAddressHasNoBusNumber()
    {
        Assert.Null(NvmlProvider.PciBus("index 0"));
    }

    [Theory]
    [InlineData("8-pin #1", "功耗", "8-pin #1 功耗")]
    [InlineData("16-pin", "電壓", "16-pin 電壓")]
    [InlineData("PCIe 插槽", "電流", "PCIe 插槽電流")]
    public void SensorNamesSpaceOnlyAfterLatinText(string rail, string quantity, string expected)
    {
        Assert.Equal(expected, NvmlProvider.Label(rail, quantity));
    }
}

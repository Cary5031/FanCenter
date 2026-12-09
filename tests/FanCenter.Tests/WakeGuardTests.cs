using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Lhm;
using FanCenter.Core.Hardware.Windows;

namespace FanCenter.Tests;

/// <summary>休眠保護：不要讓監控把筆電獨顯從 D3 叫醒。</summary>
public class WakeGuardTests
{
    private const int D0 = 0;
    private const int D3 = 3;
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void SleepingGpuIsNeverPolled()
    {
        var g = new GpuWakeGuard();
        for (var s = 0; s < 60; s++)
        {
            Assert.False(g.ShouldPoll(D3, controlled: false, At(s)));
            Assert.False(g.ShouldPoll(D3, controlled: true, At(s)));
        }

        Assert.True(g.Sleeping);
    }

    [Fact]
    public void ControlledGpuIsPolledEveryTickWhileAwake()
    {
        var g = new GpuWakeGuard();
        for (var s = 0; s < 30; s++)
        {
            Assert.True(g.ShouldPoll(D0, controlled: true, At(s)));
            g.Polled(0, At(s)); // 閒置也一樣：控制需要即時資料
        }
    }

    [Fact]
    public void UnknownStateFallsBackToNormalPolling()
    {
        var g = new GpuWakeGuard();
        g.Polled(0, At(0));
        for (var s = 1; s < 10; s++)
        {
            Assert.True(g.ShouldPoll(null, controlled: false, At(s)));
        }
    }

    [Fact]
    public void BusyMonitorOnlyGpuIsPolledEveryTick()
    {
        var g = new GpuWakeGuard();
        for (var s = 0; s < 20; s++)
        {
            Assert.True(g.ShouldPoll(D0, controlled: false, At(s)));
            g.Polled(80, At(s));
        }
    }

    [Fact]
    public void IdleGpuIsLeftAloneSoItCanSleep()
    {
        var g = new GpuWakeGuard();
        Assert.True(g.ShouldPoll(D0, controlled: false, At(0)));
        g.Polled(0, At(0)); // 啟動時讀一次：閒置

        // 被我們叫醒後的短暫 D0：不再查詢，讓它回到休眠
        Assert.False(g.ShouldPoll(D0, controlled: false, At(1)));
        Assert.False(g.ShouldPoll(D3, controlled: false, At(2)));
        Assert.False(g.ShouldPoll(D3, controlled: false, At(3)));

        // 系統短暫喚醒一下又睡回去：不跟著查詢
        Assert.False(g.ShouldPoll(D0, controlled: false, At(4)));
        Assert.False(g.ShouldPoll(D3, controlled: false, At(5)));
    }

    [Fact]
    public void SustainedWakeIsDetectedAndBusyGpuResumesFullPolling()
    {
        var g = new GpuWakeGuard();
        g.ShouldPoll(D0, controlled: false, At(0));
        g.Polled(0, At(0));
        Assert.False(g.ShouldPoll(D3, controlled: false, At(1)));

        // 有程式開始使用它：持續醒著，超過 3 秒才讀一次確認
        Assert.False(g.ShouldPoll(D0, controlled: false, At(10)));
        Assert.False(g.ShouldPoll(D0, controlled: false, At(11)));
        Assert.False(g.ShouldPoll(D0, controlled: false, At(12)));
        Assert.True(g.ShouldPoll(D0, controlled: false, At(13)));
        g.Polled(95, At(13));

        // 確認忙碌後恢復每週期查詢
        for (var s = 14; s < 20; s++)
        {
            Assert.True(g.ShouldPoll(D0, controlled: false, At(s)));
            g.Polled(95, At(s));
        }
    }

    [Fact]
    public void IdleChecksBackOffWhileGpuStaysAwake()
    {
        var g = new GpuWakeGuard();
        g.ShouldPoll(D0, controlled: false, At(0));
        g.Polled(0, At(0));

        // 一直醒著（例如接著螢幕）但閒置：確認間隔 3 → 6 → 12 秒封頂
        var polls = new List<int>();
        for (var s = 1; s <= 60; s++)
        {
            if (g.ShouldPoll(D0, controlled: false, At(s)))
            {
                polls.Add(s);
                g.Polled(1, At(s));
            }
        }

        Assert.Equal(new[] { 3, 9, 21, 33, 45, 57 }, polls);
    }

    [Fact]
    public void DisplayOffSlowsOnlyNonEssentialComponents()
    {
        var never = DateTime.MinValue;

        // 螢幕開啟：每週期（或依慢速除數）讀取
        Assert.True(LhmProvider.IsDue(displayOff: false, essential: false, divisor: 1, phase: 7, never, At(0)));
        Assert.False(LhmProvider.IsDue(displayOff: false, essential: false, divisor: 3, phase: 7, never, At(0)));
        Assert.True(LhmProvider.IsDue(displayOff: false, essential: false, divisor: 3, phase: 9, never, At(0)));

        // 螢幕關閉：控溫用到的元件照常讀取
        Assert.True(LhmProvider.IsDue(displayOff: true, essential: true, divisor: 1, phase: 7, At(0), At(1)));

        // 螢幕關閉：只供顯示的元件每 10 秒一次
        Assert.True(LhmProvider.IsDue(displayOff: true, essential: false, divisor: 1, phase: 7, never, At(0)));
        Assert.False(LhmProvider.IsDue(displayOff: true, essential: false, divisor: 1, phase: 7, At(0), At(9)));
        Assert.True(LhmProvider.IsDue(displayOff: true, essential: false, divisor: 1, phase: 7, At(0), At(10)));
    }

    [Theory]
    [InlineData("00000000:01:00.0", 1u, 0u, 0u)]
    [InlineData("00000000:04:00.0", 4u, 0u, 0u)]
    [InlineData("0000:0A:1F.3", 10u, 31u, 3u)]
    public void ParsesNvmlBusId(string busId, uint bus, uint device, uint function)
    {
        Assert.True(DevicePowerState.TryParseBusId(busId, out var b, out var d, out var f));
        Assert.Equal((bus, device, function), (b, d, f));
    }

    [Fact]
    public void RejectsMalformedBusId()
    {
        Assert.False(DevicePowerState.TryParseBusId("index 0", out _, out _, out _));
    }
}

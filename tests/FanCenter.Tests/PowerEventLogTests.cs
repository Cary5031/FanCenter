using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

public sealed class PowerEventLogTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fancenter-ups-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = Start;

    private string FilePath => Path.Combine(_dir, "ups-events.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static UpsReading Mains(double volts = 115) => new()
    {
        InputVoltage = volts, OutputVoltage = 115, LoadPercent = 40, ActivePower = 400, RuntimeSeconds = 1200,
        LowTransfer = 94, HighTransfer = 140, AcPresent = true, Overload = false, Buck = false,
    };

    private static UpsReading Battery(double volts = 0) => Mains(volts) with { AcPresent = false };

    /// <summary>每 2 秒一筆，和實際的讀取間隔相同。</summary>
    private void Feed(PowerEventLog log, UpsReading reading, int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            _now += TimeSpan.FromSeconds(2);
            log.Add(reading, _now);
        }
    }

    private static PowerEventLog Create(string? path = null) => new(NullLog.Instance, path);

    [Fact]
    public void NormalMainsHasNoEvents()
    {
        var log = Create(FilePath);
        for (var i = 0; i < 200; i++)
        {
            Feed(log, Mains(113 + (i % 5)));
        }

        Assert.Empty(log.Events);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void OutageIsRecordedWithDurationAndLowestVoltage()
    {
        var log = Create();
        Feed(log, Mains(), 5);
        Feed(log, Battery(), 30);
        var open = Assert.Single(log.Events);
        Assert.Null(open.EndUtc);
        Assert.Contains("進行中", open.DurationText);

        Feed(log, Mains(), 5);
        var e = Assert.Single(log.Events);
        Assert.Equal(PowerEventKind.Outage, e.Kind);
        Assert.Equal("停電", e.Title);
        Assert.Equal(TimeSpan.FromSeconds(60), e.Duration); // 從第一筆異常到第一筆正常
        Assert.Equal("約 1 分 0 秒", e.DurationText);
        Assert.Equal("最低 0 V", e.Extreme);
        Assert.False(e.Interrupted);
    }

    [Fact]
    public void ShortDipFarFromTransferLimitIsSag()
    {
        var log = Create();
        Feed(log, Mains(), 5);
        Feed(log, Mains(102)); // 離 94 V 還有 8 V，但比平常低 11%
        Feed(log, Mains(), 3);

        var e = Assert.Single(log.Events);
        Assert.Equal(PowerEventKind.Sag, e.Kind);
        Assert.Equal("最低 102 V", e.Extreme);
        Assert.Equal(TimeSpan.FromSeconds(2), e.Duration);
    }

    [Theory]
    [InlineData(98, PowerEventKind.Sag)]
    [InlineData(136, PowerEventKind.Swell)]
    public void VoltageNearTransferLimitIsRecorded(double volts, PowerEventKind kind)
    {
        var log = Create();
        Feed(log, Mains(volts), 3); // 一啟動就偏離，沒有平常的電壓可以比較
        Assert.Equal(kind, Assert.Single(log.Events).Kind);
    }

    [Fact]
    public void SagThatBecomesOutageIsOneEvent()
    {
        var log = Create();
        Feed(log, Mains(), 5);
        Feed(log, Mains(97), 2);
        Feed(log, Battery(88), 5);
        Feed(log, Mains(), 5);

        var e = Assert.Single(log.Events);
        Assert.Equal(PowerEventKind.Outage, e.Kind);
        Assert.Equal("改用電池供電", e.Title); // 市電還有 88 V，不是停電
        Assert.Equal(TimeSpan.FromSeconds(14), e.Duration);
        Assert.Equal(88, e.MinVolts);
    }

    [Fact]
    public void FlickerWithinSettleTimeIsOneEvent()
    {
        var log = Create();
        Feed(log, Mains(), 5);
        for (var i = 0; i < 4; i++)
        {
            Feed(log, Battery());
            Feed(log, Mains());
        }

        Feed(log, Mains(), 5);
        Assert.Single(log.Events);
    }

    [Fact]
    public void NewSafeVoltageLevelStopsBeingAnomalous()
    {
        var log = Create();
        Feed(log, Mains(120), 10);
        Feed(log, Mains(107), 1800); // 換到另一個安全的位準，持續一小時
        Assert.NotNull(Assert.Single(log.Events).EndUtc);
    }

    [Fact]
    public void OverloadIsSeparateFromMains()
    {
        var log = Create();
        Feed(log, Mains(), 3);
        Feed(log, Battery() with { Overload = true, LoadPercent = 108 }, 3);
        Assert.Equal(2, log.Events.Count);
        Feed(log, Mains(), 5);

        var overload = Assert.Single(log.Events, e => e.Kind == PowerEventKind.Overload);
        Assert.Equal("最高 108%", overload.Extreme);
        Assert.Null(overload.MinVolts);
        Assert.All(log.Events, e => Assert.NotNull(e.EndUtc));
    }

    [Fact]
    public void ClosedEventsSurviveRestart()
    {
        var log = Create(FilePath);
        Feed(log, Mains(), 3);
        Feed(log, Battery(), 5);
        Feed(log, Mains(), 5);

        Assert.Equal(log.Events, Create(FilePath).Events);
    }

    /// <summary>停電到電腦關機：重新開機時市電已恢復，只知道最後看到的時間。</summary>
    [Fact]
    public void OutageUntilShutdownIsMarkedInterrupted()
    {
        var log = Create(FilePath);
        Feed(log, Mains(), 3);
        Feed(log, Battery(), 40);
        var began = log.Events[0].StartUtc;

        _now += TimeSpan.FromHours(2);
        var next = Create(FilePath);
        Feed(next, Mains(), 5);

        var e = Assert.Single(next.Events);
        Assert.True(e.Interrupted);
        Assert.Equal(began, e.StartUtc);
        Assert.InRange(e.Duration.TotalSeconds, 48, 80); // 每 30 秒存一次
        Assert.Contains("至少", e.DurationText);
        Assert.Equal(next.Events, Create(FilePath).Events);
    }

    [Fact]
    public void RestartDuringOutageContinuesSameEvent()
    {
        var log = Create(FilePath);
        Feed(log, Mains(), 3);
        Feed(log, Battery(), 5);
        var began = log.Events[0].StartUtc;

        _now += TimeSpan.FromMinutes(2);
        var next = Create(FilePath);
        Feed(next, Battery(), 2);
        Feed(next, Mains(), 5);

        var e = Assert.Single(next.Events);
        Assert.Equal(began, e.StartUtc);
        Assert.False(e.Interrupted);
        Assert.InRange(e.Duration.TotalSeconds, 120, 150);
    }

    [Fact]
    public void DamagedFileIsIgnoredAndReplaced()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "[{ 壞掉");
        var log = Create(FilePath);
        Assert.Empty(log.Events);
        Feed(log, Battery(), 1);
        Assert.Single(Create(FilePath).Events);
    }

    [Fact]
    public void KeepsOnlyLatestEvents()
    {
        var log = Create();
        for (var i = 0; i < PowerEventLog.MaxEvents + 5; i++)
        {
            Feed(log, Battery());
            Feed(log, Mains(), 5);
        }

        Assert.Equal(PowerEventLog.MaxEvents, log.Events.Count);
        Assert.True(log.Events[0].StartUtc > log.Events[^1].StartUtc);
    }

    [Fact]
    public void AlertsFollowOutageAndRestoration()
    {
        var ups = new FakeUps { Reading = Mains() };
        using var provider = Provider(ups);
        Assert.Empty(provider.Alerts);

        ups.Reading = Battery();
        Step(provider, 1);
        var outage = Assert.Single(provider.Alerts).Alert;
        Assert.Equal(("ups-outage", AlertSeverity.Critical, true), (outage.Key, outage.Severity, outage.Notify));
        Assert.Contains("20 分鐘", outage.Message);

        ups.Reading = Mains();
        Step(provider, 4);
        var restored = Assert.Single(provider.Alerts).Alert;
        Assert.Equal(("ups-restored", AlertSeverity.Info), (restored.Key, restored.Severity));

        Step(provider, 40);
        Assert.Empty(provider.Alerts);
        Assert.Single(provider.PowerEvents);
    }

    [Fact]
    public void VoltageAlertNeedsToPersistButOverloadDoesNot()
    {
        var ups = new FakeUps { Reading = Mains() };
        using var provider = Provider(ups);

        ups.Reading = Mains(97);
        Step(provider, 3);
        Assert.Empty(provider.Alerts);
        Step(provider, 4);
        Assert.Equal("ups-voltage", Assert.Single(provider.Alerts).Alert.Key);

        ups.Reading = Mains() with { Overload = true, LoadPercent = 110 };
        Step(provider, 1);
        Assert.Contains(provider.Alerts, a => a.Alert is { Key: "ups-overload", Severity: AlertSeverity.Critical });
    }

    /// <summary>讀不到 UPS 時不知道現況，不可以一直顯示停電。</summary>
    [Fact]
    public void StaleReadingHasNoAlerts()
    {
        var ups = new FakeUps { Reading = Mains() };
        using var provider = Provider(ups);
        ups.Reading = Battery();
        Step(provider, 1);
        Assert.Single(provider.Alerts);

        provider.Update(_now + UpsProvider.MaxAge + TimeSpan.FromSeconds(1));
        Assert.Empty(provider.Alerts);
    }

    [Fact]
    public void LimitsAndFlagsArePublished()
    {
        var registry = new HardwareRegistry();
        using var provider = new UpsProvider(NullLog.Instance, () => new FakeUps { Reading = Mains() with { Buck = true } });
        provider.Open(registry);
        var device = Assert.Single(registry.Devices);
        Assert.Equal(94, device.FindByRole(SensorRole.UpsLowTransfer)!.Value);
        Assert.Equal(140, device.FindByRole(SensorRole.UpsHighTransfer)!.Value);
        Assert.Equal(0, device.FindByRole(SensorRole.UpsOverload)!.Value);
        Assert.Equal(1, device.FindByRole(SensorRole.UpsAvr)!.Value);
    }

    private UpsProvider Provider(FakeUps ups)
    {
        _now = DateTime.UtcNow;
        var provider = new UpsProvider(NullLog.Instance, () => ups);
        provider.Open(new HardwareRegistry());
        return provider;
    }

    private void Step(UpsProvider provider, int count)
    {
        for (var i = 0; i < count; i++)
        {
            _now += TimeSpan.FromSeconds(2);
            provider.Poll(_now);
            provider.Update(_now);
        }
    }

    private sealed class FakeUps : IUpsDevice
    {
        public string Name => "UPS";

        public UpsReading Reading { get; set; } = new();

        public UpsReading Read() => Reading;

        public void Dispose()
        {
        }
    }
}

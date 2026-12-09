using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Amd;
using FanCenter.Core.Hardware.Minisforum;
using FanCenter.Core.Hardware.Windows;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>AI X1 Pro：EC 風扇轉速表與 Ryzen SMU 功耗上限（都用假的硬體，不碰真的 EC／SMU）。</summary>
public sealed class X1ProTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fancenter-x1pro-" + Guid.NewGuid().ToString("N"));

    public X1ProTests() => Directory.CreateDirectory(_dir);

    private string JournalPath => Path.Combine(_dir, "recovery.json");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static (MinisforumEcProvider Provider, HardwareRegistry Registry, X1ProFanControlPeer Peer) OpenEc(FakeEc ec, bool peerRunning = false, bool allowControl = true)
    {
        var peer = new X1ProFanControlPeer(() => peerRunning);
        var provider = new MinisforumEcProvider(NullLog.Instance, allowControl, peer, () => ec);
        var registry = new HardwareRegistry();
        provider.Open(registry);
        return (provider, registry, peer);
    }

    private static IFanChannel Aux(HardwareRegistry registry) => registry.Fans.Single(f => f.Id.EndsWith("/fan/aux", StringComparison.Ordinal));

    private static IFanChannel MainFan(HardwareRegistry registry) => registry.Fans.Single(f => f.Id.EndsWith("/fan/cpu", StringComparison.Ordinal));

    // ───────────────────────────── 轉速表 ─────────────────────────────

    [Fact]
    public void AuxTableIsUniformAndMainTableIsAFloor()
    {
        Assert.Equal(new byte[] { 14, 14, 14, 14 }, X1ProEc.AuxUniform(5));
        Assert.Equal(new byte[] { 60, 60, 60, 60 }, X1ProEc.AuxUniform(60));
        Assert.Equal(X1ProEc.Main.DefaultDuties, X1ProEc.MainFloor(0));
        Assert.Equal(new byte[] { 30, 30, 30, 30, 32, 36, 41, 51 }, X1ProEc.MainFloor(30));

        // 保底永遠不低於 BIOS 預設、而且逐段不遞減
        for (var floor = 0; floor <= 100; floor += 5)
        {
            var table = X1ProEc.MainFloor(floor);
            Assert.All(table.Zip(X1ProEc.Main.DefaultDuties), p => Assert.True(p.First >= p.Second));
            Assert.All(table.Zip(table.Skip(1)), p => Assert.True(p.Second >= p.First));
        }
    }

    [Fact]
    public void AuxFanIsControlledAndBiosDefaultsAreRestoredOnRelease()
    {
        var ec = new FakeEc();
        var (provider, registry, peer) = OpenEc(ec);
        using (provider)
        {
            var aux = Aux(registry);
            Assert.True(aux.CanControl);
            Assert.Equal(60, aux.FailsafePercent);
            Assert.Contains(SensorRole.MemoryModuleTemperature, aux.CoolingRoles!);

            aux.SetPercent(60);
            Assert.Equal(new byte[] { 60, 60, 60, 60 }, ec.Duties(X1ProEc.Aux));
            Assert.Equal(X1ProEc.Main.DefaultDuties, ec.Duties(X1ProEc.Main));
            Assert.True(peer.HeldByUs, "改寫轉速表期間要持有 X1Pro-FanControl 的鎖，它才不會同時啟動來搶");

            aux.Release();
            Assert.Equal(X1ProEc.Aux.DefaultDuties, ec.Duties(X1ProEc.Aux));
            Assert.False(peer.HeldByUs);
        }
    }

    [Fact]
    public void MainFanOnlyRaisesTheBiosTable()
    {
        var ec = new FakeEc();
        var (provider, registry, _) = OpenEc(ec);
        using (provider)
        {
            var main = MainFan(registry);
            main.SetPercent(30);
            Assert.Equal(X1ProEc.MainFloor(30), ec.Duties(X1ProEc.Main));

            // EC 依 CPU 溫度選段：90°C 時 BIOS 表是 41%，比保底 30% 高
            ec.Memory[X1ProEc.CpuTemperature] = 90;
            provider.Update(DateTime.UtcNow);
            Assert.Equal(41, main.EffectivePercent(30));
            Assert.Equal(55, main.EffectivePercent(55));

            main.Release();
            Assert.Equal(X1ProEc.Main.DefaultDuties, ec.Duties(X1ProEc.Main));
        }
    }

    [Fact]
    public void UnknownSignatureBlocksWritesToThatTable()
    {
        var ec = new FakeEc();
        ec.Memory[X1ProEc.Aux.SignatureRegisters[0]] = 40; // 門檻溫度和 BIOS 1.08 不同（BIOS 改版或 FAN Mode 改過）
        var (provider, registry, _) = OpenEc(ec);
        using (provider)
        {
            var aux = Aux(registry);
            Assert.False(aux.CanControl);
            Assert.Contains("門檻溫度", aux.ReadOnlyReason);
            Assert.Throws<HardwareException>(() => aux.SetPercent(60));
            Assert.Equal(X1ProEc.Aux.DefaultDuties, ec.Duties(X1ProEc.Aux));
            Assert.Contains(provider.Alerts, a => a.Alert.Key == "minisforum-ec-signature:aux");

            Assert.True(MainFan(registry).CanControl, "主風扇的簽章正確，仍可控制");
        }
    }

    [Fact]
    public void RunningPeerMakesFansReadOnlyAndItsTableIsLeftAlone()
    {
        var ec = new FakeEc();
        ec.Load(X1ProEc.Aux, [45, 45, 45, 45]); // X1Pro-FanControl 正在控制副風扇
        var (provider, registry, _) = OpenEc(ec, peerRunning: true);
        using (provider)
        {
            var aux = Aux(registry);
            Assert.False(aux.CanControl);
            Assert.False(MainFan(registry).CanControl);
            Assert.Contains("X1Pro-FanControl", aux.ReadOnlyReason);
            Assert.Throws<HardwareException>(() => aux.SetPercent(60));

            aux.Release();
            Assert.Equal(new byte[] { 45, 45, 45, 45 }, ec.Duties(X1ProEc.Aux));
            Assert.Contains(provider.Alerts, a => a.Alert.Key == "minisforum-ec-peer");
        }
    }

    [Fact]
    public void ControlDisabledInSettingsIsReadOnly()
    {
        var ec = new FakeEc();
        var (provider, registry, _) = OpenEc(ec, allowControl: false);
        using (provider)
        {
            Assert.False(Aux(registry).CanControl);
            Assert.Contains("設定", Aux(registry).ReadOnlyReason);
            Assert.Equal(0, ec.Writes);
        }
    }

    [Fact]
    public void OverriddenTableIsReappliedAndReported()
    {
        var ec = new FakeEc();
        var (provider, registry, _) = OpenEc(ec);
        using (provider)
        {
            var aux = Aux(registry);
            aux.SetPercent(60);
            var t0 = DateTime.UtcNow;

            // 其他程式（例如 aux-fan.ps1）把轉速表改掉
            ec.Load(X1ProEc.Aux, [30, 30, 30, 30]);
            provider.Update(t0.AddSeconds(6));
            Assert.Equal(new byte[] { 60, 60, 60, 60 }, ec.Duties(X1ProEc.Aux));
            Assert.Equal(1, provider.ExternalOverrides);
            Assert.Contains(provider.Alerts, a => a.Alert.Key == "minisforum-ec-override");

            // 睡眠喚醒後 EC 回到 BIOS 預設：重新套用，但不算被其他程式改掉
            ec.Load(X1ProEc.Aux);
            provider.Update(t0.AddSeconds(60));
            Assert.Equal(new byte[] { 60, 60, 60, 60 }, ec.Duties(X1ProEc.Aux));
            Assert.Equal(1, provider.ExternalOverrides);
            aux.Release();
        }
    }

    [Fact]
    public void SingleMisreadIsNotMistakenForAnOverride()
    {
        var ec = new FakeEc();
        var (provider, registry, _) = OpenEc(ec);
        using (provider)
        {
            var aux = Aux(registry);
            aux.SetPercent(60);
            var writes = ec.Writes;

            // 和作業系統的 EC 存取交錯：第二段讀錯一次，再讀一次就正確，不算被改掉、也不重寫
            ec.CorruptOnce[X1ProEc.Aux.DutyRegisters[1]] = 22;
            provider.Update(DateTime.UtcNow.AddSeconds(6));
            Assert.Equal(0, provider.ExternalOverrides);
            Assert.Equal(writes, ec.Writes);
            Assert.DoesNotContain(provider.Alerts, a => a.Alert.Key == "minisforum-ec-override");
            Assert.Equal(60, aux.DutySensor!.Value);
            aux.Release();
        }
    }

    [Fact]
    public void SignatureIsRecheckedBeforeReapplyingAndEveryMinute()
    {
        var ec = new FakeEc();
        var (provider, registry, _) = OpenEc(ec);
        using (provider)
        {
            var aux = Aux(registry);
            aux.SetPercent(60);
            var t0 = DateTime.UtcNow;

            // 副風扇的門檻溫度和轉速表都被改掉：重新套用前先確認簽章，不符就停止寫入，不把轉速表寫回去
            foreach (var register in X1ProEc.Aux.DutyRegisters)
            {
                ec.Memory[register] = 30;
            }

            ec.Memory[X1ProEc.Aux.SignatureRegisters[0]] = 40;
            provider.Update(t0.AddSeconds(6));
            Assert.False(aux.CanControl);
            Assert.Contains("門檻溫度", aux.ReadOnlyReason);
            Assert.Equal(new byte[] { 30, 30, 30, 30 }, ec.Duties(X1ProEc.Aux));

            // 主風扇只有門檻溫度被改：簽章每分鐘重讀一次（每 5 秒的轉速表讀取不含簽章）
            ec.Memory[X1ProEc.Main.SignatureRegisters[^1]] = 0xB1;
            for (var s = 12; s <= 54; s += 6)
            {
                provider.Update(t0.AddSeconds(s));
            }

            Assert.True(MainFan(registry).CanControl, "一分鐘內不重讀簽章");
            provider.Update(t0.AddSeconds(61));
            Assert.False(MainFan(registry).CanControl);
        }
    }

    // ───────────────────────────── CPU 功耗上限 ─────────────────────────────

    [Fact]
    public void SmuLimitMappingOnlyLowersBelowTheOriginalMaximum()
    {
        var baseline = new SmuLimits(54, 65, 60);
        Assert.Equal(baseline, SmuLimits.Map(65, baseline));
        Assert.Equal(new SmuLimits(40, 40, 40), SmuLimits.Map(40, baseline));
        Assert.Equal(new SmuLimits(54, 58, 58), SmuLimits.Map(58, baseline));
        Assert.Equal(new SmuLimits(70, 70, 70), SmuLimits.Map(70, baseline));

        // 每個上限都隨設定值單調遞增
        var previous = SmuLimits.Map(15, baseline);
        for (var w = 16; w <= 75; w++)
        {
            var current = SmuLimits.Map(w, baseline);
            Assert.True(current.Stapm >= previous.Stapm && current.Fast >= previous.Fast && current.Slow >= previous.Slow, $"{w} W");
            previous = current;
        }

        Assert.Equal("54/65/60 W", baseline.ToString());
        Assert.Equal("40 W", SmuLimits.Uniform(40).ToString());
        Assert.Null(SmuLimits.From([54, 65]));
        Assert.Null(SmuLimits.From([54, 65, double.NaN]));
        Assert.Equal(baseline, SmuLimits.From([54, 65, 60]));
    }

    [Fact]
    public void ImplausiblePmTablesAreRejected()
    {
        Assert.True(RyzenSmuProvider.IsPlausible([54, 40, 65, 50, 60, 45]));
        Assert.False(RyzenSmuProvider.IsPlausible([54, 40, 65, 50, 60]));
        Assert.False(RyzenSmuProvider.IsPlausible([54, 40, float.NaN, 50, 60, 45]));
        Assert.False(RyzenSmuProvider.IsPlausible([0, 40, 65, 50, 60, 45]));
        Assert.False(RyzenSmuProvider.IsPlausible([54, 40, 65, 5000, 60, 45]));
    }

    private (RyzenSmuProvider Provider, HardwareRegistry Registry, IPowerLimitChannel Channel) OpenSmu(FakeSmu smu, RecoveryJournal? journal = null, bool peerRunning = false)
    {
        var provider = new RyzenSmuProvider(NullLog.Instance, journal, allowControl: true, new X1ProFanControlPeer(() => peerRunning), () => smu);
        var registry = new HardwareRegistry();
        provider.Open(registry);
        return (provider, registry, registry.PowerLimits.Single());
    }

    [Fact]
    public void CpuPowerLimitIsAppliedJournaledAndRestoredPerLimit()
    {
        var smu = new FakeSmu();
        var journal = new RecoveryJournal(JournalPath);
        var (provider, _, channel) = OpenSmu(smu, journal);
        using (provider)
        {
            Assert.True(channel.CanControl);
            Assert.Equal(65, channel.DefaultWatts);
            Assert.Equal(65, channel.CurrentLimitWatts);
            Assert.Equal(75, channel.MaxWatts);
            Assert.Equal(15, channel.MinWatts);

            channel.SetLimit(40);
            Assert.Equal(new SmuLimits(40, 40, 40), smu.Limits);
            Assert.Equal(new uint[] { 0x14, 0x15, 0x16 }, smu.Commands.Select(c => c.Command));
            Assert.Contains("\"SmuLimits\"", File.ReadAllText(JournalPath));

            provider.Update(DateTime.UtcNow.AddSeconds(1));
            Assert.True(channel.IsAt(40));
            Assert.False(channel.IsAt(65));

            channel.Restore(65);
            Assert.Equal(new SmuLimits(54, 65, 60), smu.Limits);
            Assert.False(File.Exists(JournalPath), "還原後不再需要當機還原記錄");
        }
    }

    [Fact]
    public void CrashedSessionRestoresTheOriginalThreeLimits()
    {
        // 上次 FanCenter 把三個上限都壓到 40 W 後當掉
        var channelId = "cpu:ryzen-smu#0/power-limit";
        var crashed = new RecoveryJournal(JournalPath);
        crashed.Update(s =>
        {
            s.PowerLimitRestore[channelId] = 65;
            s.SmuLimits = [54, 65, 60];
        });

        var smu = new FakeSmu { Stapm = 40, Fast = 40, Slow = 40 };
        var journal = new RecoveryJournal(JournalPath);
        Assert.NotNull(journal.Previous);
        var provider = new RyzenSmuProvider(NullLog.Instance, journal, allowControl: true, new X1ProFanControlPeer(() => false), () => smu);
        using var hub = new HardwareHub(new IHardwareProvider[] { provider }, NullLog.Instance);
        var engine = new ControlEngine(hub, new AppConfig(), new ModelStore(null), journal, NullLog.Instance);
        engine.Initialize();

        Assert.Equal(new SmuLimits(54, 65, 60), smu.Limits);
        Assert.False(File.Exists(JournalPath));
        engine.Shutdown();
    }

    [Fact]
    public void ExternalOverrideOfCpuLimitsIsDetected()
    {
        var smu = new FakeSmu();
        var (provider, _, channel) = OpenSmu(smu);
        using (provider)
        {
            var t0 = DateTime.UtcNow;
            channel.SetLimit(40);
            provider.Update(t0.AddSeconds(5));
            Assert.Equal(0, provider.ExternalOverrides);

            // UXTU 之類的工具把上限改回去
            smu.Stapm = 54;
            smu.Fast = 65;
            smu.Slow = 60;
            provider.Update(t0.AddSeconds(10));
            Assert.Equal(1, provider.ExternalOverrides);
            Assert.False(channel.IsAt(40));
            Assert.Contains(provider.Alerts, a => a.Alert.Key == "smu-override");
            channel.Restore(65);
        }
    }

    [Fact]
    public void CpuLimitsAreReadOnlyWhilePeerRunsOrForUnknownTables()
    {
        var (provider, _, channel) = OpenSmu(new FakeSmu(), peerRunning: true);
        using (provider)
        {
            Assert.False(channel.CanControl);
            Assert.Contains("X1Pro-FanControl", channel.ReadOnlyReason);
            Assert.Throws<HardwareException>(() => channel.SetLimit(40));
        }

        var unknown = new RyzenSmuProvider(NullLog.Instance, null, allowControl: true, new X1ProFanControlPeer(() => false), () => new FakeSmu { PmTableVersion = 0x400005 });
        var registry = new HardwareRegistry();
        unknown.Open(registry);
        Assert.False(unknown.IsActive);
        Assert.Empty(registry.PowerLimits);
        Assert.Contains("0x400005", unknown.Status);
        unknown.Dispose();
    }

    [Fact]
    public void SmuRejectionIsReported()
    {
        var smu = new FakeSmu { Response = 0xFE };
        var (provider, _, channel) = OpenSmu(smu);
        using (provider)
        {
            var ex = Assert.Throws<HardwareException>(() => channel.SetLimit(40));
            Assert.Contains("0x14", ex.Message);
        }
    }

    // ───────────────────────────── NVMe ─────────────────────────────

    [Fact]
    public void NvmeCriticalWarningsAreDescribed()
    {
        Assert.Equal("溫度超過門檻", NvmeStorageProvider.DescribeCriticalWarning(0x02));
        Assert.Contains("可用備用空間", NvmeStorageProvider.DescribeCriticalWarning(0x05));
        Assert.Contains("可靠度下降", NvmeStorageProvider.DescribeCriticalWarning(0x05));
        Assert.Contains("唯讀", NvmeStorageProvider.DescribeCriticalWarning(0x08));
        Assert.Equal("警告位元 0x40", NvmeStorageProvider.DescribeCriticalWarning(0x40));
    }
}

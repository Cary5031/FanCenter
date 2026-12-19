using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Minisforum;
using FanCenter.Core.Hardware.Msi;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Model;

namespace FanCenter.Cli;

internal static class Commands
{
    public static void PrintHelp()
    {
        Console.WriteLine("""
            FanCenter 命令列工具

            用法：fancenter <命令> [參數]

              list [--ids]                 列出偵測到的裝置、感測器、風扇與功耗通道（唯讀）
              monitor [--seconds 30] [--interval 1]
                                           即時監看溫度、功耗與風扇轉速（唯讀）
              profile [--count 15] [--interval 1]
                                           量測各硬體來源與元件的讀取耗時（唯讀）
              simulate [--minutes 24] [--profile Balanced] [--csv 路徑]
                                           在模擬硬體上比較「原廠曲線」與「智慧控溫」
              simulate --trace [--every 5] [--from 秒] [--power] [--ceiling 70]
                                           逐步追蹤智慧控制器的內部狀態（調校用）
              fan-test <風扇Id或序號> <百分比> [--seconds 15] [--allow-low] [--enable-msi]
                                           暫時設定風扇轉速，結束後自動交還硬體
              power-test <通道Id或序號> <瓦數> [--seconds 15] [--allow-higher]
                                           暫時設定功耗上限，結束後自動還原
              restore                      還原上次異常結束留下的硬體設定
              msi-dump [--full]            傾印 MSI 筆電 EC 診斷資訊（唯讀）
              x1pro-dump                   傾印 Minisforum AI X1 Pro 的 EC 風扇表、溫度與 CPU 功耗上限（唯讀）

            讀取大部分感測器與控制硬體需要系統管理員權限。
            """);
    }

    public static int Unknown(string command)
    {
        Console.Error.WriteLine($"未知的命令：{command}");
        PrintHelp();
        return 2;
    }

    // ───────────────────────────── list ─────────────────────────────

    public static int List(CliOptions options)
    {
        WarnIfNotAdmin();
        var config = new ConfigStore(ConfigStore.DefaultDirectory).Load();
        var log = new AppLog(null, LogLevel.Info, echoToConsole: options.Has("verbose"));
        using var hub = new HardwareHub(RealProviders(log, journal: null, config), log);
        hub.Open();
        Thread.Sleep(800);
        hub.Update(DateTime.UtcNow);

        Section("硬體提供者");
        foreach (var provider in hub.Providers)
        {
            Console.WriteLine($"  {(provider.IsActive ? "●" : "○")} {TextWidth.PadRight(provider.Name, 22)} {provider.Status}");
        }

        var fanIndex = 0;
        var limitIndex = 0;
        foreach (var device in hub.Registry.Devices)
        {
            Console.WriteLine();
            Section($"[{device.Kind}] {device.Name}");
            Console.WriteLine($"  Id：{device.Id}");
            if (device.Detail is not null)
            {
                Console.WriteLine($"  說明：{device.Detail}");
            }

            foreach (var group in device.Sensors.GroupBy(s => s.Kind).OrderBy(g => g.Key))
            {
                Console.WriteLine($"  ▸ {KindName(group.Key)}");
                foreach (var sensor in group)
                {
                    var value = sensor.Value is double v ? $"{v.ToString("0.##", CultureInfo.InvariantCulture)} {sensor.Unit}" : "-";
                    var role = sensor.Role == SensorRole.None ? string.Empty : $"［{SensorRoleNames.Of(sensor.Role)}］";
                    Console.WriteLine($"    {TextWidth.PadRight(sensor.Name, 34)} {TextWidth.PadLeft(value, 14)}  {role}");
                    if (options.Has("ids"))
                    {
                        Console.WriteLine($"      {sensor.Id}");
                    }
                }
            }

            if (device.Fans.Count > 0)
            {
                Console.WriteLine("  ▸ 風扇通道");
                foreach (var fan in device.Fans)
                {
                    var control = fan.CanControl
                        ? $"可控 {fan.MinPercent:0}–{fan.MaxPercent:0}%{(fan.AllowsZero ? "（可停轉）" : string.Empty)}"
                        : "僅監控";
                    var rpm = fan.RpmSensor?.Value is double r ? $"{r:0} RPM" : "- RPM";
                    var duty = fan.DutySensor?.Value is double d ? $"{d:0}%" : "-";
                    Console.WriteLine($"    #{fanIndex++} {TextWidth.PadRight(fan.Name, 16)} {TextWidth.PadRight(control, 22)} 目前 {duty} / {rpm}");
                    Console.WriteLine($"       {fan.Id}");
                }
            }

            if (device.PowerLimits.Count > 0)
            {
                Console.WriteLine("  ▸ 功耗上限");
                foreach (var limit in device.PowerLimits)
                {
                    var range = limit.CanControl ? $"可調 {limit.MinWatts:0}–{limit.MaxWatts:0} W" : "唯讀";
                    Console.WriteLine($"    #{limitIndex++} {limit.Name}：{range}，預設 {limit.DefaultWatts:0} W，目前 {limit.CurrentLimitWatts?.ToString("0") ?? "-"} W");
                    Console.WriteLine($"       {limit.Id}");
                }
            }

            if (device.PowerModes.Count > 0)
            {
                Console.WriteLine("  ▸ 效能模式");
                foreach (var mode in device.PowerModes)
                {
                    var current = mode.Options.FirstOrDefault(o => o.Key == mode.CurrentKey)?.Name ?? mode.CurrentKey ?? "-";
                    Console.WriteLine($"    {mode.Name}：目前「{current}」{(mode.CanControl ? string.Empty : "（僅顯示）")}");
                    Console.WriteLine($"       選項：{string.Join("、", mode.Options.Select(o => $"{o.Name}({o.Key})"))}");
                    Console.WriteLine($"       {mode.Id}");
                }
            }
        }

        // FanCenter 執行中時還原記錄是它目前的控制記錄，不是異常結束留下的
        using var idle = InstanceLock.TryAcquire();
        var journal = new RecoveryJournal(new ConfigStore(ConfigStore.DefaultDirectory).RecoveryPath);
        if (idle is not null && journal.Previous is not null)
        {
            Console.WriteLine();
            Console.WriteLine("⚠ 偵測到上次異常結束留下的還原記錄，請執行「fancenter restore」或啟動 FanCenter 自動還原。");
        }

        return 0;
    }

    // ───────────────────────────── monitor ─────────────────────────────

    public static int Monitor(CliOptions options)
    {
        WarnIfNotAdmin();
        var seconds = options.Double("seconds", 30);
        var interval = Math.Max(0.25, options.Double("interval", 1));
        var config = new ConfigStore(ConfigStore.DefaultDirectory).Load();
        var log = new AppLog(null, LogLevel.Warning, echoToConsole: options.Has("verbose"));
        using var hub = new HardwareHub(RealProviders(log, journal: null, config), log);
        hub.Open();

        var cancelled = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancelled = true;
        };

        Console.WriteLine($"監看 {seconds:0} 秒（Ctrl+C 結束）…");
        var watch = Stopwatch.StartNew();
        while (!cancelled && watch.Elapsed.TotalSeconds < seconds)
        {
            hub.Update(DateTime.UtcNow);
            Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {MonitorLine(hub)}");
            Thread.Sleep(TimeSpan.FromSeconds(interval));
        }

        return 0;
    }

    /// <summary>量測各硬體提供者（與其內部元件）每次讀取的耗時，找出拖慢控制週期的來源。</summary>
    public static int Profile(CliOptions options)
    {
        WarnIfNotAdmin();
        var count = (int)Math.Clamp(options.Double("count", 15), 1, 600);
        var interval = Math.Clamp(options.Double("interval", 1), 0, 10);
        var config = new ConfigStore(ConfigStore.DefaultDirectory).Load();
        var log = new AppLog(null, LogLevel.Warning, echoToConsole: options.Has("verbose"));
        using var hub = new HardwareHub(RealProviders(log, journal: null, config), log);
        var watch = Stopwatch.StartNew();
        hub.Open();
        Console.WriteLine($"初始化：{watch.Elapsed.TotalMilliseconds:0} ms");

        var totals = new List<double>();
        var process = Process.GetCurrentProcess();
        var cpuMs = 0.0;
        for (var i = 0; i < count; i++)
        {
            process.Refresh();
            var cpuBefore = process.TotalProcessorTime;
            watch.Restart();
            hub.Update(DateTime.UtcNow);
            totals.Add(watch.Elapsed.TotalMilliseconds);
            process.Refresh();
            if (i >= 2)
            {
                cpuMs += (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            }

            Console.Write($"\r讀取 {i + 1}/{count}：{totals[^1],7:0.0} ms   ");
            if (i < count - 1 && interval > 0)
            {
                Thread.Sleep(TimeSpan.FromSeconds(interval));
            }
        }

        Console.WriteLine();
        Section("各來源讀取耗時（ms，平滑平均／最大）");
        foreach (var timing in hub.Timings.OrderByDescending(t => t.Average))
        {
            Console.WriteLine($"  {TextWidth.PadRight(timing.Name, 34)} {timing.Average,8:0.0} {timing.Max,8:0.0}");
            if (hub.Providers.FirstOrDefault(p => p.Name == timing.Name) is IProviderBreakdown breakdown)
            {
                foreach (var (name, avg, max) in breakdown.Breakdown.OrderByDescending(b => b.AverageMilliseconds))
                {
                    Console.WriteLine($"    · {TextWidth.PadRight(name, 32)} {avg,8:0.0} {max,8:0.0}");
                }
            }
        }

        var steady = totals.Skip(Math.Min(2, totals.Count - 1)).ToList();
        Console.WriteLine();
        Console.WriteLine($"  每次讀取合計：平均 {steady.Average():0.0} ms，最大 {totals.Max():0.0} ms（略過前 2 次暖機）");
        if (count > 2)
        {
            // CPU 時間遠小於經過時間代表多半在等驅動回應，而不是在忙碌運算
            Console.WriteLine($"  每次讀取的 CPU 時間：平均 {cpuMs / (count - 2):0.0} ms");
        }

        return 0;
    }

    private static string MonitorLine(HardwareHub hub)
    {
        var parts = new List<string>();
        foreach (var gpu in hub.Registry.OfKind(DeviceKind.Gpu))
        {
            var hot = gpu.FindByRole(SensorRole.GpuHotSpotTemperature)?.Value;
            var mem = gpu.FindByRole(SensorRole.GpuMemoryTemperature)?.Value;
            var core = gpu.FindByRole(SensorRole.GpuCoreTemperature)?.Value;
            var power = gpu.FindByRole(SensorRole.GpuPower)?.Value;
            var fan = gpu.Fans.Select(f => f.RpmSensor?.Value).FirstOrDefault(v => v.HasValue);
            if (core is null && hot is null && power is null)
            {
                continue;
            }

            parts.Add($"{ConfigFactory.ShortDeviceName(gpu)}[核 {F(core)} 熱 {F(hot)} 存 {F(mem)} | {F(power, "0")}W | {F(fan, "0")}rpm]");
        }

        var cpuTemp = ConfigFactory.BestCpuTemperature(hub.Registry)?.Value;
        var cpuPower = hub.Registry.Sensors.Where(s => s.Role == SensorRole.CpuPower && s.Value.HasValue).OrderBy(s => s.RolePriority).FirstOrDefault()?.Value;
        parts.Add($"CPU[{F(cpuTemp)}°C {F(cpuPower)}W]");

        foreach (var laptop in hub.Registry.OfKind(DeviceKind.Laptop))
        {
            var rpms = laptop.Fans.Select(f => F(f.RpmSensor?.Value, "0"));
            parts.Add($"EC風扇[{string.Join("/", rpms)}]");
        }

        foreach (var board in hub.Registry.Devices.Where(d => d.Kind is DeviceKind.Motherboard or DeviceKind.Cooler))
        {
            // 有轉速就顯示轉速；讀不到轉速的（例如 EC 風扇表）顯示工作週期
            var fans = board.Fans
                .Where(f => f.RpmSensor?.Value > 0 || f.DutySensor?.Value is not null)
                .Select(f => f.RpmSensor?.Value > 0 ? $"{f.Name} {F(f.RpmSensor!.Value, "0")}" : $"{f.Name} {F(f.DutySensor!.Value, "0")}%");
            var text = string.Join(" ", fans);
            if (text.Length > 0)
            {
                parts.Add($"主機板[{text}]");
            }
        }

        var modules = hub.Registry.Sensors
            .Where(s => s.Role == SensorRole.MemoryModuleTemperature)
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => F(s.Value))
            .ToList();
        if (modules.Count > 0)
        {
            parts.Add($"記憶體[{string.Join("/", modules)}°C]");
        }

        var drives = hub.Registry.Devices
            .Select(d => d.FindByRole(SensorRole.StorageTemperature)?.Value)
            .Where(v => v.HasValue)
            .Select(v => F(v, "0"))
            .ToList();
        if (drives.Count > 0)
        {
            parts.Add($"SSD[{string.Join("/", drives)}°C]");
        }

        return string.Join("  ", parts);
    }

    // ───────────────────────────── simulate ─────────────────────────────

    public static int Simulate(CliOptions options)
    {
        var minutes = options.Double("minutes", WorkloadScript.Demo.TotalSeconds / 60.0);
        var profile = options.Enum("profile", AcousticProfile.Balanced);
        var seconds = minutes * 60;
        if (options.Has("trace"))
        {
            Trace(options, profile, seconds);
            return 0;
        }

        Console.WriteLine($"模擬 {minutes:0.#} 分鐘負載（閒置 → 遊戲 → AI 推論 → 3D 算圖），每秒一個控制週期…");
        var watch = Stopwatch.StartNew();
        var runs = new List<BenchRun>
        {
            SimulationBench.Run("原廠自動曲線", SimulationBench.Stock, seconds),
            SimulationBench.Run($"智慧控溫·{ProfileName(profile)}", SimulationBench.Smart(profile, power: false), seconds),
            SimulationBench.Run("智慧控溫＋功耗調節·風扇上限70%", SimulationBench.Smart(profile, power: true, gpuFanCeiling: 70), seconds),
        };
        Console.WriteLine($"（耗時 {watch.ElapsedMilliseconds} ms）");
        Console.WriteLine();
        Console.WriteLine(SimulationBench.Compare(runs));

        if (options.Get("csv") is string path)
        {
            WriteCsv(runs, path);
            Console.WriteLine($"已輸出 {Path.GetFullPath(path)}");
        }

        return 0;
    }

    /// <summary>逐步追蹤智慧控制器內部狀態（調校用）。</summary>
    private static void Trace(CliOptions options, AcousticProfile profile, double seconds)
    {
        var every = Math.Max(1, (int)options.Double("every", 5));
        var from = options.Double("from", 0);
        var power = options.Has("power");
        double? ceiling = options.Get("ceiling") is not null ? options.Double("ceiling", 100) : null;
        var step = 0;
        SimulationBench.Run("trace", SimulationBench.Smart(profile, power, ceiling), seconds, observe: s =>
        {
            step++;
            if (step % every != 0 || step < from)
            {
                return;
            }

            var fan = s.Fans.First(f => f.FanId == SimulationBench.GpuFan);
            var limit = BenchRun.PowerLimitOf(SimulationBench.PowerLimit)(s);
            var parts = fan.Smart?.Constraints.Select(c =>
                $"{(c.Governing ? "*" : " ")}{c.Role.ToString()[3..6]} T{F(c.Temperature)} P{F(c.Predicted)} ss{F(c.SteadyState, "0")} ff{F(c.Feedforward, "0")} d{c.Demand:0} n{c.ModelSamples} c{c.ModelConfidence:0.0} δ{c.Correction:0.0}")
                ?? Enumerable.Empty<string>();
            var phase = TextWidth.PadRight(s.SimulationPhase ?? string.Empty, 14);
            Console.WriteLine($"{step,5} {phase} fan {F(fan.CommandedPercent, "0"),3} dem {F(fan.DemandPercent, "0"),3} lim {F(limit, "0")} | {string.Join(" | ", parts)}");
        });
    }

    private static void WriteCsv(IReadOnlyList<BenchRun> runs, string path)
    {
        var sb = new StringBuilder();
        sb.Append("time,phase");
        foreach (var run in runs)
        {
            foreach (var column in new[] { "mem", "hot", "core", "fan", "power", "limit" })
            {
                sb.Append($",{run.Name}:{column}");
            }
        }

        sb.AppendLine();
        var count = runs.Min(r => r.Samples.Count);
        for (var i = 0; i < count; i++)
        {
            var first = runs[0].Samples[i];
            sb.Append(CultureInfo.InvariantCulture, $"{first.Time},{first.Phase}");
            foreach (var run in runs)
            {
                var s = run.Samples[i].Snapshot;
                foreach (var value in new[]
                         {
                             s.Value(SimulationBench.Memory),
                             s.Value(SimulationBench.HotSpot),
                             s.Value(SimulationBench.Core),
                             s.Value(SimulationBench.GpuFanDuty),
                             s.Value(SimulationBench.GpuPower),
                             BenchRun.PowerLimitOf(SimulationBench.PowerLimit)(s),
                         })
                {
                    sb.Append(',').Append(value?.ToString("0.##", CultureInfo.InvariantCulture));
                }
            }

            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    // ───────────────────────────── fan-test ─────────────────────────────

    public static int FanTest(CliOptions options)
    {
        WarnIfNotAdmin();
        var key = options.Require(0, "風扇 Id 或序號");
        var percent = options.RequireDouble(1, "百分比");
        var seconds = options.Double("seconds", 15);
        if (percent is < 0 or > 100)
        {
            throw new CliException("百分比必須介於 0 到 100");
        }

        if (percent < 30 && !options.Has("allow-low"))
        {
            throw new CliException("為了安全，測試轉速至少 30%（確定要更低請加 --allow-low）");
        }

        using var instance = InstanceLock.TryAcquire() ?? throw new CliException("FanCenter 正在控制硬體（GUI 或其他命令），請先關閉再測試");
        var store = new ConfigStore(ConfigStore.DefaultDirectory);
        var config = store.Load();
        if (options.Has("enable-msi"))
        {
            config.EnableMsiEcControl = true;
        }

        var log = new AppLog(store.LogDirectory, LogLevel.Info, echoToConsole: true);
        var journal = new RecoveryJournal(store.RecoveryPath);
        if (journal.Previous is not null)
        {
            throw new CliException("有上次異常結束的還原記錄，請先執行「fancenter restore」");
        }

        using var hub = new HardwareHub(RealProviders(log, journal, config), log);
        hub.Open();
        var fans = hub.Fans.ToList();
        var fan = Resolve(fans, key, f => f.Id) ?? throw new CliException($"找不到風扇：{key}（請用 list 查看）");
        if (!fan.CanControl)
        {
            throw new CliException($"{fan.Name} 不支援軟體控制" + (fan.Device.Kind == DeviceKind.Laptop ? "（MSI EC 控制為實驗功能，可加 --enable-msi）" : string.Empty));
        }

        Console.WriteLine($"風扇：{ConfigFactory.ShortDeviceName(fan.Device)} / {fan.Name}（{fan.Id}）");
        Console.WriteLine("基準（硬體自動）：");
        Sample(hub, fan, 3);

        var cancelled = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancelled = true;
        };

        journal.Update(s => s.OwnedFans.Add(fan.Id));
        try
        {
            fan.SetPercent(percent);
            Console.WriteLine($"→ 設定 {percent:0}%，觀察 {seconds:0} 秒：");
            var watch = Stopwatch.StartNew();
            while (!cancelled && watch.Elapsed.TotalSeconds < seconds)
            {
                Thread.Sleep(1000);
                hub.Update(DateTime.UtcNow);
                PrintFan(fan, watch.Elapsed.TotalSeconds);
            }
        }
        finally
        {
            fan.Release();
            journal.Update(s => s.OwnedFans.Remove(fan.Id));
            Console.WriteLine("← 已交還硬體自動控制");
        }

        Sample(hub, fan, 5);
        return 0;
    }

    private static void Sample(HardwareHub hub, IFanChannel fan, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            Thread.Sleep(1000);
            hub.Update(DateTime.UtcNow);
            PrintFan(fan, i + 1);
        }
    }

    private static void PrintFan(IFanChannel fan, double t) =>
        Console.WriteLine($"   t={t,4:0}s  工作週期 {F(fan.DutySensor?.Value, "0")}%  轉速 {F(fan.RpmSensor?.Value, "0")} RPM");

    // ───────────────────────────── power-test ─────────────────────────────

    public static int PowerTest(CliOptions options)
    {
        WarnIfNotAdmin();
        var key = options.Require(0, "功耗通道 Id 或序號");
        var watts = options.RequireDouble(1, "瓦數");
        var seconds = options.Double("seconds", 15);

        using var instance = InstanceLock.TryAcquire() ?? throw new CliException("FanCenter 正在控制硬體（GUI 或其他命令），請先關閉再測試");
        var store = new ConfigStore(ConfigStore.DefaultDirectory);
        var config = store.Load();
        var log = new AppLog(store.LogDirectory, LogLevel.Info, echoToConsole: true);
        var journal = new RecoveryJournal(store.RecoveryPath);
        if (journal.Previous is not null)
        {
            throw new CliException("有上次異常結束的還原記錄，請先執行「fancenter restore」");
        }

        using var hub = new HardwareHub(RealProviders(log, journal, config), log);
        hub.Open();
        var channels = hub.PowerLimits.ToList();
        var channel = Resolve(channels, key, c => c.Id) ?? throw new CliException($"找不到功耗通道：{key}（請用 list 查看）");
        if (!channel.CanControl)
        {
            throw new CliException($"{channel.Name} 不支援調整");
        }

        if (watts < channel.MinWatts || watts > channel.MaxWatts)
        {
            throw new CliException($"瓦數必須介於 {channel.MinWatts:0}–{channel.MaxWatts:0} W");
        }

        var original = channel.CurrentLimitWatts ?? channel.DefaultWatts;
        if (watts > original && !options.Has("allow-higher"))
        {
            throw new CliException($"為了安全只測試調低（目前 {original:0} W）；確定要調高請加 --allow-higher");
        }

        Console.WriteLine($"通道：{channel.Name}（{channel.Id}），目前上限 {original:0} W");
        var cancelled = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancelled = true;
        };

        journal.Update(s => s.PowerLimitRestore[channel.Id] = original);
        try
        {
            channel.SetLimit(watts);
            Console.WriteLine($"→ 設定 {watts:0} W，觀察 {seconds:0} 秒：");
            var watch = Stopwatch.StartNew();
            while (!cancelled && watch.Elapsed.TotalSeconds < seconds)
            {
                Thread.Sleep(1000);
                hub.Update(DateTime.UtcNow);
                Console.WriteLine($"   t={watch.Elapsed.TotalSeconds,4:0}s  上限 {F(channel.CurrentLimitWatts, "0")} W  耗電 {F(channel.PowerSensor?.Value, "0.0")} W");
            }
        }
        finally
        {
            // Restore：一個通道背後有多個上限時（CPU 的 STAPM／Fast／Slow）各自還原成原值，並清掉它自己的還原記錄
            channel.Restore(original);
            journal.Update(s => s.PowerLimitRestore.Remove(channel.Id));
            Thread.Sleep(1500);
            hub.Update(DateTime.UtcNow);
            Console.WriteLine($"← 已還原為 {original:0} W（讀回 {F(channel.CurrentLimitWatts, "0")} W）");
        }

        return 0;
    }

    // ───────────────────────────── restore / msi-dump ─────────────────────────────

    public static int Restore(CliOptions options)
    {
        using var instance = InstanceLock.TryAcquire() ?? throw new CliException("FanCenter 正在執行，它會自動處理還原");
        var store = new ConfigStore(ConfigStore.DefaultDirectory);
        var journal = new RecoveryJournal(store.RecoveryPath);
        if (journal.Previous is not { } previous)
        {
            Console.WriteLine("沒有需要還原的項目。");
            return 0;
        }

        Console.WriteLine($"還原記錄（{previous.UpdatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}）：風扇 {previous.OwnedFans.Count} 個、功耗上限 {previous.PowerLimitRestore.Count} 個、效能模式 {previous.PowerModeRestore.Count} 個{(previous.Msi is null ? string.Empty : "、MSI EC 風扇曲線")}");
        var config = store.Load();
        var log = new AppLog(store.LogDirectory, LogLevel.Info, echoToConsole: true);
        using var hub = new HardwareHub(RealProviders(log, journal, config), log);
        using var engine = new ControlEngine(hub, config, new ModelStore(null), journal, log);
        engine.Initialize();
        engine.Shutdown();
        Console.WriteLine("完成。");
        return 0;
    }

    public static int MsiDump(CliOptions options)
    {
        WarnIfNotAdmin();
        MsiDiagnostics.Dump(Console.Out, options.Has("full"));
        return 0;
    }

    public static int X1ProDump(CliOptions options)
    {
        WarnIfNotAdmin();
        X1ProDiagnostics.Dump(Console.Out);
        return 0;
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static T? Resolve<T>(IReadOnlyList<T> items, string key, Func<T, string> id)
        where T : class
    {
        if (int.TryParse(key, out var index) && index >= 0 && index < items.Count)
        {
            return items[index];
        }

        return items.FirstOrDefault(i => string.Equals(id(i), key, StringComparison.OrdinalIgnoreCase));
    }

    private static void Section(string title)
    {
        Console.WriteLine($"══ {title} ══");
    }

    private static string KindName(SensorKind kind) => kind switch
    {
        SensorKind.Temperature => "溫度",
        SensorKind.Fan => "風扇轉速",
        SensorKind.Control => "風扇工作週期",
        SensorKind.Power => "功耗",
        SensorKind.Load => "負載",
        SensorKind.Clock => "時脈",
        SensorKind.Voltage => "電壓",
        SensorKind.Current => "電流",
        SensorKind.Energy => "能量",
        SensorKind.Data => "資料",
        SensorKind.Level => "等級",
        SensorKind.Throughput => "傳輸速率",
        SensorKind.Resistance => "電阻",
        _ => "其他",
    };

    private static string ProfileName(AcousticProfile profile) => profile switch
    {
        AcousticProfile.Quiet => "安靜",
        AcousticProfile.Performance => "效能",
        _ => "平衡",
    };

    private static string F(double? value, string format = "0.0") =>
        value?.ToString(format, CultureInfo.InvariantCulture) ?? "-";

    /// <summary>實體硬體的 provider。顯示卡接頭電阻基準只讀不寫：學習與存檔交給常駐的圖形介面。</summary>
    private static List<IHardwareProvider> RealProviders(ILogSink log, RecoveryJournal? journal, AppConfig config) =>
        ProviderFactory.CreateReal(log, journal, config, new ConfigStore(ConfigStore.DefaultDirectory).PowerRailsPath, powerRailsReadOnly: true);

    private static void WarnIfNotAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Console.WriteLine("⚠ 未以系統管理員身分執行：部分感測器與所有控制功能將無法使用。");
        }
    }
}

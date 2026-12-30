using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanCenter.App.Controls;
using FanCenter.App.Infrastructure;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Hardware.Nvidia;
using FanCenter.Core.Model;

namespace FanCenter.App.ViewModels;

/// <summary>總覽：GPU／CPU 儀表、風扇、溫度趨勢、智慧控溫面板與警示。</summary>
public sealed partial class OverviewViewModel : ObservableObject, IPage
{
    private static readonly SensorRole[] GpuGaugeRoles =
    {
        SensorRole.GpuHotSpotTemperature,
        SensorRole.GpuMemoryTemperature,
        SensorRole.GpuCoreTemperature,
    };

    private readonly AppHost _host;
    private HardwareLayout _layout = new(-1, Array.Empty<DeviceInfo>(), Array.Empty<ProviderInfo>());
    private AppConfig _config = new();
    private List<string> _cpuTemperatureIds = new();
    private string? _chartGpuId;
    private bool _loading;

    [ObservableProperty]
    private DeviceCardViewModel? _cpuCard;

    /// <summary>記憶體模組（SPD）與 SSD 溫度；沒有這類感測器時為 null。</summary>
    [ObservableProperty]
    private DeviceCardViewModel? _memoryCard;

    /// <summary>UPS 的負載與電壓；沒有 UPS 時為 null。</summary>
    [ObservableProperty]
    private DeviceCardViewModel? _upsCard;

    /// <summary>外接顯示卡的電源供應器；沒有開啟時為 null。</summary>
    [ObservableProperty]
    private DeviceCardViewModel? _psuCard;

    [ObservableProperty]
    private bool _hasGpu;

    [ObservableProperty]
    private bool _hasAlerts;

    [ObservableProperty]
    private bool _hasDecisions;

    [ObservableProperty]
    private IReadOnlyList<ChartSeries> _chartSeries = Array.Empty<ChartSeries>();

    [ObservableProperty]
    private DateTime _chartNow = DateTime.MinValue;

    [ObservableProperty]
    private int _chartMinutes = 5;

    [ObservableProperty]
    private AcousticProfile _profile = AcousticProfile.Balanced;

    [ObservableProperty]
    private bool _includePower = true;

    [ObservableProperty]
    private bool _smartActive;

    [ObservableProperty]
    private bool _hasPowerControl;

    /// <summary>智慧功耗調節的說明：依實際可調整的功耗上限寫 CPU、GPU 或兩者。</summary>
    [ObservableProperty]
    private string _powerHint = "風扇已達上限、溫度仍高於目標時，自動微降功耗上限，溫度回落後恢復。";

    [ObservableProperty]
    private bool _hasControllableFans;

    [ObservableProperty]
    private bool _anyControlled;

    [ObservableProperty]
    private string _smartHeadline = "未啟用";

    [ObservableProperty]
    private string _smartDetail = string.Empty;

    [ObservableProperty]
    private Tone _smartTone = Tone.Mute;

    public OverviewViewModel(AppHost host)
    {
        _host = host;
    }

    public ObservableCollection<DeviceCardViewModel> GpuCards { get; } = new();

    public ObservableCollection<FanTileViewModel> FanTiles { get; } = new();

    public ObservableCollection<DecisionViewModel> Decisions { get; } = new();

    public ObservableCollection<AlertViewModel> Alerts { get; } = new();

    public double ChartWindowSeconds => ChartMinutes * 60;

    partial void OnChartMinutesChanged(int value) => OnPropertyChanged(nameof(ChartWindowSeconds));

    // ───────────────────────────── 命令 ─────────────────────────────

    [RelayCommand]
    private void EnableSmart()
    {
        var profile = Profile;
        var power = IncludePower && HasPowerControl;
        _host.Mutate((c, r) => ConfigFactory.EnableSmart(c, r, profile, power), reload: true);
    }

    [RelayCommand]
    private void DisableAll() => _host.Mutate((c, _) => ConfigFactory.DisableAll(c), reload: true);

    partial void OnProfileChanged(AcousticProfile value)
    {
        if (_loading || !SmartActive)
        {
            return;
        }

        _host.Mutate(
            (c, _) =>
            {
                foreach (var fc in c.Fans.Values.Where(f => f.Mode == FanControlMode.Smart))
                {
                    ConfigFactory.ApplyProfile(fc.Smart, value);
                }
            },
            reload: true);
    }

    partial void OnIncludePowerChanged(bool value)
    {
        if (_loading || !SmartActive)
        {
            return;
        }

        _host.Mutate(
            (c, r) =>
            {
                foreach (var channel in r.PowerLimits.Where(p => p.CanControl))
                {
                    if (!c.PowerLimits.TryGetValue(channel.Id, out var pc))
                    {
                        pc = new PowerLimitConfig();
                        c.PowerLimits[channel.Id] = pc;
                    }

                    if (value)
                    {
                        pc.Mode = PowerLimitMode.Smart;
                    }
                    else if (pc.Mode == PowerLimitMode.Smart)
                    {
                        pc.Mode = PowerLimitMode.Unmanaged;
                    }
                }
            },
            reload: true);
    }

    // ───────────────────────────── 建立 ─────────────────────────────

    public void Rebuild(HardwareLayout layout, AppConfig config)
    {
        _layout = layout;
        GpuCards.Clear();
        // FanCenter 能實際控制的卡（風扇、功耗上限）排前面，趨勢圖也以它為準
        var gpus = Ui.DisplayOrder(layout.Devices.Where(d => d.Kind == DeviceKind.Gpu && GpuGaugeRoles.Any(r => d.Role(r) is not null))).ToList();
        for (var i = 0; i < gpus.Count; i++)
        {
            GpuCards.Add(BuildGpuCard(gpus[i], i + 1));
        }

        HasGpu = GpuCards.Count > 0;
        _chartGpuId = gpus.FirstOrDefault()?.Id;
        CpuCard = BuildCpuCard(layout);
        MemoryCard = BuildMemoryCard(layout);
        UpsCard = BuildUpsCard(layout);
        PsuCard = BuildPsuCard(layout);

        FanTiles.Clear();
        foreach (var fan in layout.Fans)
        {
            var device = layout.FindDevice(fan.DeviceId);
            FanTiles.Add(new FanTileViewModel(fan, device is null ? string.Empty : Ui.ShortDevice(device.Name)));
        }

        ApplyConfig(config, reload: true);
    }

    private DeviceCardViewModel BuildGpuCard(DeviceInfo gpu, int index)
    {
        var card = new DeviceCardViewModel(gpu.Id, Ui.ShortDevice(gpu.Name), $"GPU·{index:00}", gpu.Detail ?? string.Empty);
        foreach (var role in GpuGaugeRoles)
        {
            if (gpu.Role(role) is { } sensor)
            {
                card.Gauges.Add(new GaugeViewModel(new[] { sensor.Id }, role, Ui.RoleShort(role), Ui.RoleColor(role)));
            }
        }

        var power = gpu.Role(SensorRole.GpuPower);
        var limit = gpu.PowerLimits.FirstOrDefault();
        var load = gpu.Role(SensorRole.GpuLoad);
        var memLoad = gpu.Role(SensorRole.GpuMemoryControllerLoad);
        var reasons = gpu.Role(SensorRole.GpuThrottleReasons);
        var hotSpot = gpu.Role(SensorRole.GpuHotSpotTemperature);
        var coreTemp = gpu.Role(SensorRole.GpuCoreTemperature);
        card.PowerStateSensorId = gpu.Role(SensorRole.GpuPowerState)?.Id;
        var fans = gpu.Fans.ToList();

        if (power is not null || limit is not null)
        {
            card.Metrics.Add(new MetricViewModel("板卡功耗", "W", Ui.PowerColor, s =>
            {
                var state = limit is null ? null : s.PowerLimits.FirstOrDefault(p => p.ChannelId == limit.Id);
                var draw = s.Value(power?.Id) ?? state?.DrawWatts;
                var cap = state?.LimitWatts;
                var max = limit?.MaxWatts ?? Math.Max(100, (s.Sensors.GetValueOrDefault(power?.Id ?? string.Empty)?.Max ?? 0) * 1.2);
                return new MetricValue(Ui.Num(draw), cap is double c ? $"上限 {c:0} W" : string.Empty, draw, max, cap);
            }));
        }

        if (load is not null)
        {
            card.Metrics.Add(new MetricViewModel("核心負載", "%", Ui.CoreColor, s =>
            {
                var v = s.Value(load.Id);
                return new MetricValue(Ui.Num(v), string.Empty, v);
            }));
        }

        if (memLoad is not null)
        {
            card.Metrics.Add(new MetricViewModel("記憶體控制器", "%", Ui.MemoryColor, s =>
            {
                var v = s.Value(memLoad.Id);
                return new MetricValue(Ui.Num(v), string.Empty, v);
            }));
        }

        // 顯示記憶體與共用記憶體（和工作管理員的「專用／共用 GPU 記憶體」相同）
        if (gpu.Role(SensorRole.GpuMemoryUsed) is { } vramUsed)
        {
            card.Metrics.Add(VramMetric(vramUsed, gpu.Role(SensorRole.GpuMemoryTotal)));
        }

        if (gpu.Role(SensorRole.GpuSharedMemoryUsed) is { } sharedUsed)
        {
            card.Metrics.Add(SharedMemoryMetric(sharedUsed, gpu.Role(SensorRole.GpuSharedMemoryTotal)));
        }

        if (fans.Count > 0)
        {
            card.Metrics.Add(new MetricViewModel("風扇", "%", Ui.DutyColor, s =>
            {
                var states = s.Fans.Where(f => fans.Any(x => x.Id == f.FanId)).ToList();
                var duties = states.Select(f => f.DutyPercent ?? f.CommandedPercent).OfType<double>().ToList();
                var rpms = states.Select(f => f.Rpm).OfType<double>().ToList();
                var duty = duties.Count > 0 ? duties.Average() : (double?)null;
                return new MetricValue(Ui.Num(duty), rpms.Count > 0 ? $"{rpms.Average():0} RPM" : string.Empty, duty);
            }));
        }

        card.StatusReader = s =>
        {
            if (card.IsSleeping(s))
            {
                return new CardStatus("休眠中 · 不喚醒", Tone.Mute, string.Empty, Tone.Mute,
                    "這張 GPU 處於 D3 休眠。FanCenter 暫停查詢它，避免把它叫醒而耗電發熱；有程式使用它時會自動恢復監控。");
            }

            var state = limit is null ? null : s.PowerLimits.FirstOrDefault(p => p.ChannelId == limit.Id);
            var (text, tone) = state switch
            {
                { Throttling: true } => ($"智慧功耗調節 {state.LimitWatts:0} W", Tone.Amber),
                { Mode: PowerLimitMode.Smart } => ("智慧功耗 待命", Tone.Teal),
                { Mode: PowerLimitMode.Manual } => ($"固定上限 {state.LimitWatts:0} W", Tone.Cyan),
                _ => (string.Empty, Tone.Mute),
            };
            // 降頻原因只在有負載時有意義（筆電 GPU 閒置時驅動常態性帶著溫度降頻位元）；
            // 「功耗上限」單獨出現時容易被誤讀成設定值，明確標示這是目前限制效能的原因
            var throttle = string.Empty;
            var throttleTone = Tone.Mute;
            if (s.Value(reasons?.Id) is double bits && bits >= 0 && s.Value(load?.Id) is >= 30)
            {
                var reason = GpuThrottleReasonText.Describe((ulong)bits);
                if (reason is not ("無" or "閒置"))
                {
                    throttle = $"效能受限：{reason}";
                    var temp = s.Value(hotSpot?.Id) ?? s.Value(coreTemp?.Id);
                    throttleTone = !GpuThrottleReasonText.IsThermal((ulong)bits) ? Tone.Mute
                        : temp is < 75 ? Tone.Amber // 低溫就限制：平台溫度政策
                        : Tone.Red;
                }
            }

            return new CardStatus(text, tone, throttle, throttleTone);
        };

        return card;
    }

    private const string VramTip = "專用顯示記憶體：獨立顯示卡是卡上的 VRAM；內建顯示晶片是 BIOS 從系統記憶體劃出來的固定區域。";

    /// <summary>顯示記憶體（專用）：有總量時顯示百分比與「已用 / 總量」，沒有總量時只顯示已用 GB。</summary>
    private static MetricViewModel VramMetric(SensorInfo used, SensorInfo? total)
    {
        if (total is null)
        {
            return new MetricViewModel("顯示記憶體", "GB", Ui.ModuleColor,
                s => new MetricValue(Ui.Num(Ui.Gigabytes(s.Value(used.Id), used.Unit), "0.0")), showBar: false) { Tip = VramTip };
        }

        return new MetricViewModel("顯示記憶體", "%", Ui.ModuleColor, s =>
        {
            var gb = Ui.Gigabytes(s.Value(used.Id), used.Unit);
            var all = Ui.Gigabytes(s.Value(total.Id), total.Unit);
            if (gb is not double u || all is not double t || t <= 0)
            {
                return new MetricValue(Ui.Num(null));
            }

            var percent = 100 * u / t;
            return new MetricValue(Ui.Num(percent), $"{Ui.Num(u, "0.0")} / {Ui.Num(t)} GB", percent);
        }) { Tip = VramTip };
    }

    /// <summary>共用 GPU 記憶體：顯示已用 GB；有上限時附上限並畫橫條（NVIDIA 顯示卡沒有上限，不畫橫條）。</summary>
    private static MetricViewModel SharedMemoryMetric(SensorInfo used, SensorInfo? total)
    {
        var tip = "共用 GPU 記憶體：顯示晶片從系統記憶體借用的部分（Windows 統計，和工作管理員相同）。"
                  + (total is null ? "驅動沒有提供上限，所以不畫橫條。" : string.Empty);
        return new MetricViewModel("共用記憶體", "GB", Ui.SystemColor, s =>
        {
            var u = Ui.Gigabytes(s.Value(used.Id), used.Unit);
            var t = total is null ? null : Ui.Gigabytes(s.Value(total.Id), total.Unit);
            return new MetricValue(Ui.Num(u, "0.0"), t is double cap ? $"上限 {Ui.Num(cap)} GB" : string.Empty, u, t is double max && max > 0 ? max : 100);
        }, showBar: total is not null) { Tip = tip };
    }

    private DeviceCardViewModel? BuildCpuCard(HardwareLayout layout)
    {
        var cpu = layout.Devices.FirstOrDefault(d => d.Kind == DeviceKind.Cpu);
        // CPU 溫度來源：CPU 裝置（需 PawnIO）優先，其次筆電 EC
        _cpuTemperatureIds = layout.Sensors
            .Where(s => s.Role == SensorRole.CpuTemperature)
            .OrderBy(s => layout.FindDevice(s.DeviceId)?.Kind == DeviceKind.Cpu ? 0 : 1)
            .ThenBy(s => s.RolePriority)
            .Select(s => s.Id)
            .ToList();
        if (cpu is null && _cpuTemperatureIds.Count == 0)
        {
            return null;
        }

        var card = new DeviceCardViewModel(cpu?.Id ?? "cpu", cpu is null ? "處理器" : Ui.ShortDevice(cpu.Name), "CPU·01", cpu?.Detail ?? string.Empty);
        if (_cpuTemperatureIds.Count > 0)
        {
            card.Gauges.Add(new GaugeViewModel(_cpuTemperatureIds, SensorRole.CpuTemperature, "封裝溫度", Ui.CpuColor));
        }

        var power = layout.Sensors.Where(s => s.Role == SensorRole.CpuPower).OrderBy(s => s.RolePriority).FirstOrDefault();
        var load = layout.Sensors.Where(s => s.Role == SensorRole.CpuLoad).OrderBy(s => s.RolePriority).FirstOrDefault();
        var system = layout.Sensors.Where(s => s.Role == SensorRole.SystemTemperature).OrderBy(s => s.RolePriority).FirstOrDefault();
        var mode = layout.Devices
            .Where(d => d.Kind is DeviceKind.Cpu or DeviceKind.Laptop)
            .SelectMany(d => d.PowerModes)
            .FirstOrDefault();

        if (power is not null)
        {
            card.Metrics.Add(new MetricViewModel("封裝功耗", "W", Ui.PowerColor, s =>
            {
                var v = s.Value(power.Id);
                var max = Math.Max(45, s.Sensors.GetValueOrDefault(power.Id)?.Max ?? 0) * 1.15;
                return new MetricValue(Ui.Num(v, "0.0"), string.Empty, v, max);
            }));
        }

        if (load is not null)
        {
            card.Metrics.Add(new MetricViewModel("總負載", "%", Ui.CpuColor, s =>
            {
                var v = s.Value(load.Id);
                return new MetricValue(Ui.Num(v), string.Empty, v);
            }));
        }

        if (system is not null)
        {
            card.Metrics.Add(new MetricViewModel("機殼內溫度", "°C", Ui.SystemColor, s =>
            {
                var v = s.Value(system.Id);
                return new MetricValue(Ui.Num(v, "0.0"), string.Empty, v is double t ? t - 15 : null, 45);
            }));
        }

        if (mode is not null)
        {
            // 效能模式放在標題列的標籤，不佔數據列
            // 標籤只放模式名稱（標題列空間有限）；由 FanCenter 管理時為紫色，否則灰色，完整說明放提示
            card.StatusReader = s =>
            {
                var state = s.PowerModes.FirstOrDefault(m => m.ChannelId == mode.Id);
                var name = mode.Options.FirstOrDefault(o => o.Key == state?.CurrentKey)?.Name;
                if (name is null)
                {
                    return new CardStatus(string.Empty, Tone.Mute, string.Empty, Tone.Mute);
                }

                var managed = state is { Managed: true };
                return new CardStatus(name, managed ? Tone.Violet : Tone.Mute, string.Empty, Tone.Mute,
                    $"{mode.Name}：{name}" + (managed ? "（由 FanCenter 管理）" : "（目前未管理，可在「功耗」頁設定）"));
            };
        }

        return card;
    }

    /// <summary>
    /// 記憶體・儲存卡：每條記憶體模組與每顆 SSD 一個儀表（太多時合併成「最熱」），加上負責吹它們的風扇、記憶體使用量與 SSD 讀寫。
    /// DDR5 模組約 81°C 會自行降頻（記憶體頻寬與 LLM 解碼速度減半），所以這裡特別顯眼。
    /// </summary>
    private DeviceCardViewModel? BuildMemoryCard(HardwareLayout layout)
    {
        var modules = layout.Devices
            .Select(d => d.Role(SensorRole.MemoryModuleTemperature))
            .OfType<SensorInfo>()
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var drives = Ui.DisplayOrder(layout.Devices.Where(d => d.Role(SensorRole.StorageTemperature) is not null)).ToList();
        if (modules.Count == 0 && drives.Count == 0)
        {
            return null;
        }

        var title = modules.Count == 0 ? "儲存裝置" : drives.Count == 0 ? "記憶體" : "記憶體・儲存";
        var detail = modules.Count > 0 ? $"{modules.Count} 條模組 · 約 81°C 降頻" : string.Empty;
        var card = new DeviceCardViewModel("memory-storage", title, "RAM·SSD", detail)
        {
            ThrottleTip = "最熱的記憶體模組接近降頻溫度（DDR5 約 81°C，降頻後頻寬與 LLM 解碼速度約減半）",
        };

        // 一排最多四個儀表：模組或 SSD 太多時各自合併成一個「最熱」儀表
        var split = modules.Count + drives.Count <= 4;
        if (modules.Count > 0)
        {
            if (split || modules.Count == 1)
            {
                foreach (var module in modules)
                {
                    card.Gauges.Add(new GaugeViewModel(new[] { module.Id }, SensorRole.MemoryModuleTemperature, module.Name, Ui.ModuleColor));
                }
            }
            else
            {
                card.Gauges.Add(new GaugeViewModel(modules.Select(m => m.Id).ToList(), SensorRole.MemoryModuleTemperature, "記憶體（最熱）", Ui.ModuleColor) { Hottest = true });
            }
        }

        if (drives.Count > 0)
        {
            if (split || drives.Count == 1)
            {
                for (var i = 0; i < drives.Count; i++)
                {
                    card.Gauges.Add(new GaugeViewModel(new[] { drives[i].Role(SensorRole.StorageTemperature)!.Id }, SensorRole.StorageTemperature, drives.Count > 1 ? $"SSD {i + 1}" : "SSD", Ui.StorageColor));
                }
            }
            else
            {
                card.Gauges.Add(new GaugeViewModel(drives.Select(d => d.Role(SensorRole.StorageTemperature)!.Id).ToList(), SensorRole.StorageTemperature, "SSD（最熱）", Ui.StorageColor) { Hottest = true });
            }
        }

        // 負責吹記憶體／SSD 的風扇（例如 AI X1 Pro 的副風扇）
        var fan = layout.Fans.FirstOrDefault(f => f.CoolingRoles is { } roles && roles.Contains(SensorRole.MemoryModuleTemperature))
                  ?? layout.Fans.FirstOrDefault(f => f.CoolingRoles is { } roles && roles.Contains(SensorRole.StorageTemperature));
        if (fan is not null)
        {
            card.Metrics.Add(new MetricViewModel(fan.Name, "%", Ui.DutyColor, s =>
            {
                var state = s.Fans.FirstOrDefault(f => f.FanId == fan.Id);
                var duty = state?.DutyPercent ?? state?.CommandedPercent;
                var mode = state is null ? string.Empty : !fan.CanControl ? "僅監控" : state.Emergency ? "全速保護" : Ui.ModeName(state.Mode);
                return new MetricValue(Ui.Num(duty), mode, duty);
            }));
        }

        var ram = layout.Devices
            .Where(d => d.Kind == DeviceKind.Memory && !d.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            .SelectMany(d => d.Sensors)
            .FirstOrDefault(s => s.Kind == SensorKind.Load && !s.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase));
        if (ram is not null)
        {
            var device = layout.FindDevice(ram.DeviceId)!;
            var used = device.Sensors.FirstOrDefault(s => s.Kind == SensorKind.Data && s.Name.Contains("Used", StringComparison.OrdinalIgnoreCase));
            var available = device.Sensors.FirstOrDefault(s => s.Kind == SensorKind.Data && s.Name.Contains("Available", StringComparison.OrdinalIgnoreCase));
            card.Metrics.Add(new MetricViewModel("記憶體使用量", "%", Ui.ModuleColor, s =>
            {
                var v = s.Value(ram.Id);
                var u = s.Value(used?.Id);
                var detailText = u is double gb && s.Value(available?.Id) is double free ? $"{gb:0.0} / {gb + free:0} GB" : string.Empty;
                return new MetricValue(Ui.Num(v), detailText, v);
            }));
        }

        var rates = drives
            .Select(d => (Read: d.Sensors.FirstOrDefault(s => s.Id.EndsWith("/disk/read-rate", StringComparison.Ordinal)), Write: d.Sensors.FirstOrDefault(s => s.Id.EndsWith("/disk/write-rate", StringComparison.Ordinal))))
            .Where(r => r.Read is not null || r.Write is not null)
            .ToList();
        if (rates.Count > 0)
        {
            card.Metrics.Add(new MetricViewModel("SSD 讀寫", "MB/s", Ui.StorageColor, s =>
            {
                double? read = null, write = null;
                foreach (var (r, w) in rates)
                {
                    if (s.Value(r?.Id) is double rv)
                    {
                        read = (read ?? 0) + rv;
                    }

                    if (s.Value(w?.Id) is double wv)
                    {
                        write = (write ?? 0) + wv;
                    }
                }

                var total = read is null && write is null ? (double?)null : (read ?? 0) + (write ?? 0);
                return new MetricValue(Ui.Num(total), total is null ? string.Empty : $"讀 {read ?? 0:0} · 寫 {write ?? 0:0}", total, 2000);
            }));
        }

        card.StatusReader = s =>
        {
            var hottest = modules
                .Select(m => (Sensor: m, Value: s.Value(m.Id)))
                .Where(x => x.Value is not null)
                .OrderByDescending(x => x.Value)
                .FirstOrDefault();
            var (warn, warnTone) = hottest.Value switch
            {
                >= ControlEngine.MemoryCriticalTemperature => ($"即將降頻 {hottest.Value:0}°C", Tone.Red),
                >= ControlEngine.MemoryWarnTemperature => ($"溫度偏高 {hottest.Value:0}°C", Tone.Amber),
                _ => (string.Empty, Tone.Mute),
            };

            var state = fan is null ? null : s.Fans.FirstOrDefault(f => f.FanId == fan.Id);
            var (text, tone) = state switch
            {
                null => (string.Empty, Tone.Mute),
                { Emergency: true } => ("副風扇全速保護", Tone.Red),
                _ when !fan!.CanControl => ("僅監控", Tone.Mute),
                { Mode: FanControlMode.Smart, Controlled: true } => ("智慧控溫", Tone.Teal),
                { Mode: FanControlMode.Smart } => ("智慧控溫 待命", Tone.Teal),
                { Mode: FanControlMode.Manual } => ($"固定 {state.CommandedPercent:0}%", Tone.Amber),
                { Mode: FanControlMode.Curve } => ("溫度曲線", Tone.Violet),
                _ => ("硬體自動", Tone.Mute),
            };

            var tip = fan is null
                ? "DDR5 記憶體模組約 81°C 會自行降頻，頻寬（與 LLM 解碼速度）約減半。"
                : $"{fan.Name}：{state?.Error ?? state?.Status ?? "--"}。DDR5 記憶體模組約 81°C 會自行降頻，頻寬（與 LLM 解碼速度）約減半；"
                  + "建議把這顆風扇設為智慧控溫，它會依每條模組的溫度調整轉速（75°C 起全速保護）。";
            return new CardStatus(text, tone, warn, warnTone, tip);
        };

        return card;
    }

    /// <summary>UPS 卡：負載（附瓦數）與輸入、輸出、電池電壓，一列排開；標題列顯示市電或電池供電。</summary>
    private static DeviceCardViewModel? BuildUpsCard(HardwareLayout layout)
    {
        if (layout.Devices.FirstOrDefault(d => d.Kind == DeviceKind.Ups) is not { } ups)
        {
            return null;
        }

        var card = new DeviceCardViewModel(ups.Id, ups.Name, "UPS", ups.Detail ?? string.Empty);
        var power = ups.Role(SensorRole.UpsPower);
        var charge = ups.Role(SensorRole.UpsCharge);
        var runtime = ups.Role(SensorRole.UpsRuntime);
        var ac = ups.Role(SensorRole.UpsAcPresent);
        if (ups.Role(SensorRole.UpsLoad) is { } load)
        {
            card.Metrics.Add(new MetricViewModel("負載", "%", Ui.PowerColor, s =>
            {
                var v = s.Value(load.Id);
                return new MetricValue(Ui.Num(v), s.Value(power?.Id) is double w ? $"{w:0} W" : string.Empty, v);
            }) { Tip = "接在 UPS 供電插座上所有設備的總和，由 UPS 自己量測。" });
        }

        if (ups.Role(SensorRole.UpsOtherPower) is { } other)
        {
            card.Metrics.Add(new MetricViewModel("主機與其他（估）", "W", Ui.PowerColor, s => new MetricValue(Ui.Num(s.Value(other.Id))), showBar: false)
            {
                Tip = "由 UPS 總功率扣掉外接電源估算（電源效率以 90% 計，取 30 秒平均），包含主機、螢幕等所有插在 UPS 上的其他設備。",
            });
        }

        void AddVoltage(SensorRole role, string label, string format, SensorInfo? percent = null)
        {
            if (ups.Role(role) is { } sensor)
            {
                card.Metrics.Add(new MetricViewModel(label, "V", Ui.CoreColor,
                    s => new MetricValue(Ui.Num(s.Value(sensor.Id), format), s.Value(percent?.Id) is double p ? $"{p:0}%" : string.Empty), showBar: false));
            }
        }

        var low = ups.Role(SensorRole.UpsLowTransfer);
        var high = ups.Role(SensorRole.UpsHighTransfer);
        int NearLimit(EngineSnapshot s, double? volts) =>
            volts <= s.Value(low?.Id) + UpsProvider.NearLimitVolts ? -1 : volts >= s.Value(high?.Id) - UpsProvider.NearLimitVolts ? 1 : 0;
        var input = ups.Role(SensorRole.UpsInputVoltage);
        if (input is not null)
        {
            card.Metrics.Add(new MetricViewModel("輸入電壓", "V", Ui.CoreColor, s =>
            {
                var v = s.Value(input.Id);
                var range = s.Value(low?.Id) is double lo && s.Value(high?.Id) is double hi ? $"{lo:0}–{hi:0}" : string.Empty;
                return new MetricValue(Ui.Num(v), range, Warn: NearLimit(s, v) != 0);
            }, showBar: false) { Tip = low is null ? null : "市電電壓。旁邊是 UPS 設定的範圍，超出時會改用電池供電。" });
        }

        AddVoltage(SensorRole.UpsOutputVoltage, "輸出電壓", "0");
        AddVoltage(SensorRole.UpsBatteryVoltage, "電池電壓", "0.0", charge);

        var overload = ups.Role(SensorRole.UpsOverload);
        var avr = ups.Role(SensorRole.UpsAvr);
        card.EventsReader = s => s.PowerEvents;
        card.StatusReader = s =>
        {
            var left = s.Value(runtime?.Id) is double m ? $"約 {m:0} 分鐘" : null;
            var onBattery = s.Value(ac?.Id) < 0.5;
            if (s.Value(overload?.Id) >= 0.5)
            {
                return new CardStatus(onBattery ? "過載 · 電池供電中" : "過載", Tone.Red, string.Empty, Tone.Mute, "負載超過 UPS 的容量，UPS 可能直接斷電");
            }

            if (!onBattery)
            {
                if (NearLimit(s, s.Value(input?.Id)) is var near and not 0)
                {
                    return new CardStatus(near < 0 ? "市電電壓偏低" : "市電電壓偏高", Tone.Amber, string.Empty, Tone.Mute, "市電接近 UPS 的允許範圍，超出時會改用電池供電");
                }

                if (s.Value(avr?.Id) is >= 0.5 and var mode)
                {
                    return new CardStatus(mode >= 1.5 ? "市電供電 · 升壓中" : "市電供電 · 降壓中", Tone.Amber, string.Empty, Tone.Mute, "UPS 正在調節市電電壓，沒有使用電池");
                }
            }

            return s.Value(ac?.Id) switch
            {
                null => new CardStatus(string.Empty, Tone.Mute, string.Empty, Tone.Mute),
                >= 0.5 => new CardStatus("市電供電", Tone.Teal, string.Empty, Tone.Mute, left is null ? null : $"以目前負載估計，停電後可撐{left}"),
                _ => new CardStatus(left is null ? "電池供電中" : $"電池供電中 · 剩{left}", Tone.Red, string.Empty, Tone.Mute, "市電中斷，UPS 正在用電池供電"),
            };
        };
        return card;
    }

    /// <summary>外接電源卡：由顯示卡各供電輸入推算的輸出功率、12V 電壓（附啟動以來最低）與電流。</summary>
    private static DeviceCardViewModel? BuildPsuCard(HardwareLayout layout)
    {
        if (layout.Devices.FirstOrDefault(d => d.Role(SensorRole.PsuPower) is not null) is not { } psu)
        {
            return null;
        }

        const string tip = "電源沒有資料線接到電腦，這是由顯示卡各供電輸入加總的 12V 輸出，不含電源本身的轉換損耗。";
        var card = new DeviceCardViewModel(psu.Id, psu.Name, "PSU", psu.Detail ?? string.Empty);
        var power = psu.Role(SensorRole.PsuPower)!;
        if (psu.Role(SensorRole.PsuLoad) is { } load)
        {
            card.Metrics.Add(new MetricViewModel("負載", "%", Ui.PowerColor, s =>
            {
                var v = s.Value(load.Id);
                return new MetricValue(Ui.Num(v), s.Value(power.Id) is double w ? $"{w:0} W" : string.Empty, v);
            }) { Tip = tip });
        }
        else
        {
            card.Metrics.Add(new MetricViewModel("輸出功率", "W", Ui.PowerColor, s => new MetricValue(Ui.Num(s.Value(power.Id))), showBar: false)
            {
                Tip = tip + "在設定頁填入額定瓦數後，會顯示負載百分比。",
            });
        }

        var volts = psu.Role(SensorRole.PsuVoltage);
        if (volts is not null)
        {
            card.Metrics.Add(new MetricViewModel("12V 電壓", "V", Ui.CoreColor, s =>
                new MetricValue(Ui.Num(s.Value(volts.Id), "0.00"), s.Sensors.GetValueOrDefault(volts.Id)?.Min is double min ? $"最低 {min:0.00}" : string.Empty), showBar: false)
            {
                Tip = "各路供電輸入中最低的電壓，在顯示卡端量到，已包含線材的壓降。ATX 規格是 11.4–12.6 V。",
            });
        }

        if (psu.Role(SensorRole.PsuCurrent) is { } amps)
        {
            card.Metrics.Add(new MetricViewModel("12V 電流", "A", Ui.CoreColor, s => new MetricValue(Ui.Num(s.Value(amps.Id), "0.0")), showBar: false));
        }

        card.StatusReader = s => s.Value(volts?.Id) switch
        {
            null => new CardStatus(string.Empty, Tone.Mute, string.Empty, Tone.Mute),
            < ExternalPsuProvider.CriticalVolts => new CardStatus("電壓低於規格", Tone.Red, string.Empty, Tone.Mute),
            < ExternalPsuProvider.WarnVolts => new CardStatus("電壓偏低", Tone.Amber, string.Empty, Tone.Mute),
            _ => new CardStatus("電壓正常", Tone.Teal, string.Empty, Tone.Mute),
        };
        return card;
    }

    // ───────────────────────────── 設定 ─────────────────────────────

    public void ApplyConfig(AppConfig config, bool reload)
    {
        _config = config;
        foreach (var gauge in AllCards().SelectMany(c => c.Gauges))
        {
            var constraint = FindConstraint(config, gauge.SensorIds);
            gauge.Target = constraint?.Target;
            gauge.Critical = constraint?.Critical ?? SmartTuningTable.Targets(gauge.Role, AcousticProfile.Balanced).Critical;
        }

        _loading = true;
        try
        {
            var controllable = _layout.Fans.Where(f => f.CanControl).ToList();
            HasControllableFans = controllable.Count > 0;
            var smart = controllable
                .Select(f => config.Fans.GetValueOrDefault(f.Id))
                .Where(fc => fc is { Mode: FanControlMode.Smart })
                .ToList();
            SmartActive = smart.Count > 0;
            if (smart.FirstOrDefault() is { } first)
            {
                Profile = first.Smart.Profile;
            }

            var limits = _layout.Devices.SelectMany(d => d.PowerLimits).Where(p => p.CanControl).ToList();
            HasPowerControl = limits.Count > 0;
            var kinds = _layout.Devices.Where(d => d.PowerLimits.Any(p => p.CanControl)).Select(d => d.Kind).ToHashSet();
            var target = (kinds.Contains(DeviceKind.Cpu), kinds.Contains(DeviceKind.Gpu)) switch
            {
                (true, true) => "CPU／GPU ",
                (true, false) => "CPU ",
                (false, true) => "GPU ",
                _ => null,
            };
            PowerHint = target is null
                ? "風扇已達上限、溫度仍高於目標時，自動微降功耗上限，溫度回落後恢復（目前沒有可調整的功耗上限）。"
                : $"風扇已達上限、溫度仍高於目標時，自動微降 {target}功耗上限，溫度回落後恢復。";
            if (SmartActive && HasPowerControl)
            {
                IncludePower = limits.Any(p => config.PowerLimits.GetValueOrDefault(p.Id)?.Mode == PowerLimitMode.Smart);
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private IEnumerable<DeviceCardViewModel> AllCards()
    {
        foreach (var card in GpuCards)
        {
            yield return card;
        }

        if (CpuCard is { } cpu)
        {
            yield return cpu;
        }

        if (MemoryCard is { } memory)
        {
            yield return memory;
        }

        if (UpsCard is { } ups)
        {
            yield return ups;
        }

        if (PsuCard is { } psu)
        {
            yield return psu;
        }
    }

    /// <summary>找出引用此感測器的智慧控溫條件（優先使用模型的主要條件）。</summary>
    private ThermalConstraintConfig? FindConstraint(AppConfig config, IReadOnlyList<string> sensorIds) =>
        _layout.Fans
            .Select(f => config.Fans.GetValueOrDefault(f.Id))
            .Where(fc => fc is { Mode: FanControlMode.Smart })
            .SelectMany(fc => fc!.Smart.Constraints)
            .Where(c => c.Enabled && sensorIds.Contains(c.SensorId, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(c => c.UseModel)
            .ThenBy(c => c.Target)
            .FirstOrDefault();

    // ───────────────────────────── 即時更新 ─────────────────────────────

    public void Update(EngineSnapshot snapshot)
    {
        var smartStatus = snapshot.Fans
            .Where(f => f.Smart is not null)
            .SelectMany(f => f.Smart!.Constraints)
            .ToList();

        foreach (var card in AllCards())
        {
            var sleeping = card.IsSleeping(snapshot);
            foreach (var gauge in card.Gauges)
            {
                if (sleeping)
                {
                    gauge.Value = null;
                    gauge.Predicted = null;
                    gauge.SubLabel = "休眠中";
                    continue;
                }

                var id = gauge.Hottest
                    ? gauge.SensorIds.Where(i => snapshot.Value(i) is not null).OrderByDescending(i => snapshot.Value(i)).FirstOrDefault() ?? gauge.SensorIds[0]
                    : gauge.SensorIds.FirstOrDefault(i => snapshot.Value(i) is not null) ?? gauge.SensorIds[0];
                gauge.ActiveSensorId = id;
                gauge.Value = snapshot.Value(id);
                var status = smartStatus.FirstOrDefault(c => string.Equals(c.SensorId, id, StringComparison.OrdinalIgnoreCase));
                gauge.Predicted = status?.Predicted;
                var peak = snapshot.Sensors.GetValueOrDefault(id)?.Max;
                gauge.SubLabel = gauge.Target is double t
                    ? status?.Predicted is double p ? $"目標 {t:0} · 預測 {p:0}" : $"目標 {t:0}°C"
                    : peak is double m ? $"峰值 {m:0}°C" : string.Empty;
            }

            card.Update(snapshot);
        }

        foreach (var tile in FanTiles)
        {
            tile.Update(snapshot);
        }

        UpdateDecisions(snapshot);
        UpdateAlerts(snapshot);
        UpdateChart(snapshot);

        AnyControlled = snapshot.Fans.Any(f => f.Controlled) || snapshot.PowerLimits.Any(p => p.Owned);
        var smartFans = snapshot.Fans.Count(f => f.Mode == FanControlMode.Smart);
        var controlled = snapshot.Fans.Count(f => f.Mode == FanControlMode.Smart && f.Controlled);
        if (smartFans == 0)
        {
            SmartHeadline = "未啟用";
            SmartTone = Tone.Mute;
            SmartDetail = HasControllableFans ? "風扇目前由硬體／驅動程式自動控制" : "沒有偵測到可由軟體控制的風扇";
        }
        else if (snapshot.Fans.Any(f => f.Emergency))
        {
            SmartHeadline = "臨界保護";
            SmartTone = Tone.Red;
            SmartDetail = "溫度達臨界值，相關風扇已全速運轉";
        }
        else
        {
            SmartHeadline = "運作中";
            SmartTone = Tone.Teal;
            var throttling = snapshot.PowerLimits.Count(p => p.Throttling);
            SmartDetail = $"{controlled} / {smartFans} 個風扇 · {Ui.ProfileName(Profile)}模式"
                          + (throttling > 0 ? " · 功耗調節中" : string.Empty);
        }
    }

    private void UpdateDecisions(EngineSnapshot snapshot)
    {
        var rows = snapshot.Fans
            .Where(f => f.Mode == FanControlMode.Smart && f.Smart is { AllStale: false })
            .ToList();
        Ui.Sync(
            Decisions,
            rows,
            d => d.FanId,
            f => f.FanId,
            f => new DecisionViewModel(f.FanId, FanName(f.FanId)),
            (d, f) => d.Update(f));
        HasDecisions = Decisions.Count > 0;
    }

    private void UpdateAlerts(EngineSnapshot snapshot)
    {
        Ui.Sync(
            Alerts,
            snapshot.Alerts,
            a => a.Key,
            a => a.Key,
            a => new AlertViewModel(a.Key),
            (vm, a) => vm.Update(a));
        HasAlerts = Alerts.Count > 0;
    }

    private void UpdateChart(EngineSnapshot snapshot)
    {
        var since = snapshot.TimeUtc.AddSeconds(-ChartWindowSeconds - 5);
        var series = new List<ChartSeries>();
        if (_layout.FindDevice(_chartGpuId) is { } gpu)
        {
            foreach (var role in GpuGaugeRoles)
            {
                if (gpu.Role(role) is { } sensor)
                {
                    series.Add(new ChartSeries(Ui.RoleShort(role), Ui.RoleColor(role), _host.History.Get(sensor.Id, since), Fill: role == SensorRole.GpuMemoryTemperature));
                }
            }

            if (gpu.Fans.FirstOrDefault(f => f.DutySensorId is not null) is { } fan)
            {
                series.Add(new ChartSeries("GPU 風扇", Ui.DutyColor, _host.History.Get(fan.DutySensorId, since), RightAxis: true, Dashed: true, Unit: "%"));
            }
        }

        var cpu = _cpuTemperatureIds.FirstOrDefault(i => snapshot.Value(i) is not null);
        if (cpu is not null)
        {
            series.Add(new ChartSeries("CPU", Ui.CpuColor, _host.History.Get(cpu, since)));
        }

        // 記憶體模組：畫目前最熱的一條（降頻看的是最熱的那條）
        var module = MemoryCard?.Gauges
            .Where(g => g.Role == SensorRole.MemoryModuleTemperature)
            .SelectMany(g => g.SensorIds)
            .Where(i => snapshot.Value(i) is not null)
            .OrderByDescending(i => snapshot.Value(i))
            .FirstOrDefault();
        if (module is not null)
        {
            series.Add(new ChartSeries("記憶體", Ui.ModuleColor, _host.History.Get(module, since)));
        }

        ChartSeries = series;
        ChartNow = snapshot.TimeUtc;
    }

    private string FanName(string fanId)
    {
        var fan = _layout.Fans.FirstOrDefault(f => f.Id == fanId);
        if (fan is null)
        {
            return fanId;
        }

        var device = _layout.FindDevice(fan.DeviceId);
        return device is { Kind: DeviceKind.Gpu } ? $"{Ui.ShortDevice(device.Name)} {fan.Name}" : fan.Name;
    }

    /// <summary>系統匣提示文字。</summary>
    public string TooltipText()
    {
        var parts = new List<string>();
        foreach (var gauge in GpuCards.Take(1).SelectMany(c => c.Gauges))
        {
            if (gauge.Value is double v)
            {
                parts.Add($"{gauge.Label} {v:0}°C");
            }
        }

        if (CpuCard?.Gauges.FirstOrDefault()?.Value is double cpu)
        {
            parts.Add($"CPU {cpu:0}°C");
        }

        if (MemoryCard?.Gauges.Where(g => g.Role == SensorRole.MemoryModuleTemperature).Select(g => g.Value).Max() is double ram)
        {
            parts.Add($"記憶體 {ram:0}°C");
        }

        var head = SmartActive ? $"FanCenter · 智慧控溫（{Ui.ProfileName(Profile)}）" : "FanCenter";
        return parts.Count == 0 ? head : head + "\n" + string.Join(" · ", parts);
    }
}

public readonly record struct MetricValue(string Text, string Detail = "", double? Bar = null, double BarMax = 100, double? Marker = null, bool Warn = false);

public readonly record struct CardStatus(string Text, Tone Tone, string Throttle, Tone ThrottleTone, string? Tip = null);

/// <summary>一張裝置卡片（GPU 或 CPU）。</summary>
public sealed partial class DeviceCardViewModel : ObservableObject
{
    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private Tone _statusTone = Tone.Mute;

    [ObservableProperty]
    private string _throttleText = string.Empty;

    [ObservableProperty]
    private Tone _throttleTone = Tone.Mute;

    /// <summary>狀態標籤的提示文字（null 時不顯示提示）。</summary>
    [ObservableProperty]
    private string? _statusTip;

    /// <summary>D3 休眠中：卡片收成一列說明，不顯示空白儀表。</summary>
    [ObservableProperty]
    private bool _sleeping;

    public DeviceCardViewModel(string deviceId, string name, string code, string detail)
    {
        DeviceId = deviceId;
        Name = name;
        Code = code;
        Detail = detail;
    }

    public string DeviceId { get; }

    public string Name { get; }

    public string Code { get; }

    public string Detail { get; }

    /// <summary>標題列左側警示標籤的提示文字。</summary>
    public string ThrottleTip { get; init; } = "GPU 目前降低時脈的原因（驅動回報）";

    public ObservableCollection<GaugeViewModel> Gauges { get; } = new();

    public ObservableCollection<MetricViewModel> Metrics { get; } = new();

    public Func<EngineSnapshot, CardStatus>? StatusReader { get; set; }

    /// <summary>供電異常紀錄（UPS 卡）；null 時不顯示這一區。</summary>
    public Func<EngineSnapshot, IReadOnlyList<PowerEvent>?>? EventsReader { get; set; }

    /// <summary>最近幾筆供電異常，一行一筆。</summary>
    [ObservableProperty]
    private string _eventsText = string.Empty;

    [ObservableProperty]
    private string? _eventsTip;

    private const int EventsShown = 3;
    private const int EventsInTip = 20;

    private void UpdateEvents(EngineSnapshot snapshot)
    {
        if (EventsReader?.Invoke(snapshot) is not { } events)
        {
            return;
        }

        static string Line(PowerEvent e) =>
            $"{e.StartUtc.ToLocalTime():M/d HH:mm}　{e.Title}　{e.DurationText}{(e.Extreme is { } x ? $"，{x}" : string.Empty)}";
        EventsText = events.Count == 0 ? "尚無紀錄" : string.Join(Environment.NewLine, events.Take(EventsShown).Select(Line));
        EventsTip = events.Count > EventsShown
            ? string.Join(Environment.NewLine, events.Take(EventsInTip).Select(Line)) + (events.Count > EventsInTip ? $"{Environment.NewLine}…共 {events.Count} 筆" : string.Empty)
            : null;
    }

    /// <summary>GPU 的 PnP 電源狀態感測器（0＝D0 … 3＝D3）；沒有則為 null。</summary>
    public string? PowerStateSensorId { get; set; }

    /// <summary>裝置處於 D3 休眠（FanCenter 不查詢它，溫度等數值都已過期）。</summary>
    public bool IsSleeping(EngineSnapshot snapshot) => PowerStateSensorId is { } id && snapshot.Value(id) is >= 2.5;

    public void Update(EngineSnapshot snapshot)
    {
        Sleeping = IsSleeping(snapshot);
        UpdateEvents(snapshot);
        foreach (var metric in Metrics)
        {
            metric.Update(snapshot);
        }

        if (StatusReader?.Invoke(snapshot) is { } status)
        {
            StatusText = status.Text;
            StatusTone = status.Tone;
            ThrottleText = status.Throttle;
            ThrottleTone = status.ThrottleTone;
            StatusTip = status.Tip;
        }
    }
}

/// <summary>弧形儀表（一個溫度）。</summary>
public sealed partial class GaugeViewModel : ObservableObject
{
    [ObservableProperty]
    private double? _value;

    [ObservableProperty]
    private double? _target;

    [ObservableProperty]
    private double? _critical;

    [ObservableProperty]
    private double? _predicted;

    [ObservableProperty]
    private string _subLabel = string.Empty;

    public GaugeViewModel(IReadOnlyList<string> sensorIds, SensorRole role, string label, Color accent)
    {
        SensorIds = sensorIds;
        ActiveSensorId = sensorIds.FirstOrDefault();
        Role = role;
        Label = label;
        Accent = accent;
    }

    /// <summary>候選感測器（依優先順序，取第一個有數值的；<see cref="Hottest"/> 時取最高的）。</summary>
    public IReadOnlyList<string> SensorIds { get; }

    /// <summary>顯示候選感測器中溫度最高的一個（例如多條記憶體模組合併成一個儀表）。</summary>
    public bool Hottest { get; init; }

    public string? ActiveSensorId { get; set; }

    public SensorRole Role { get; }

    public string Label { get; }

    public Color Accent { get; }
}

/// <summary>卡片上的一行數據（數值＋橫條）。</summary>
public sealed partial class MetricViewModel : ObservableObject
{
    private readonly Func<EngineSnapshot, MetricValue> _read;

    [ObservableProperty]
    private string _text = "--";

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private double? _bar;

    [ObservableProperty]
    private double _barMax = 100;

    [ObservableProperty]
    private double? _marker;

    /// <summary>數值接近界限：以警示色顯示。</summary>
    [ObservableProperty]
    private bool _warn;

    public MetricViewModel(string label, string unit, Color accent, Func<EngineSnapshot, MetricValue> read, bool showBar = true)
    {
        Label = label;
        Unit = unit;
        Accent = accent;
        ShowBar = showBar;
        _read = read;
    }

    public string Label { get; }

    public string Unit { get; }

    public Color Accent { get; }

    public bool ShowBar { get; }

    /// <summary>滑鼠停在這一行時的說明（null 時沒有提示）。</summary>
    public string? Tip { get; init; }

    public void Update(EngineSnapshot snapshot)
    {
        var v = _read(snapshot);
        Text = v.Text;
        Detail = v.Detail;
        Bar = v.Bar;
        BarMax = v.BarMax;
        Marker = v.Marker;
        Warn = v.Warn;
    }
}

/// <summary>總覽的風扇小卡。</summary>
public sealed partial class FanTileViewModel : ObservableObject
{
    [ObservableProperty]
    private double? _rpm;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDuty))]
    [NotifyPropertyChangedFor(nameof(ShowRpm))]
    [NotifyPropertyChangedFor(nameof(ShowSeparator))]
    private double? _duty;

    [ObservableProperty]
    private string _modeText = "自動";

    [ObservableProperty]
    private Tone _modeTone = Tone.Mute;

    [ObservableProperty]
    private Color _accent = Ui.CoreColor;

    [ObservableProperty]
    private string _status = string.Empty;

    public FanTileViewModel(FanInfo info, string deviceName)
    {
        Id = info.Id;
        Name = info.Name;
        DeviceName = deviceName;
        CanControl = info.CanControl;
        HasRpmSensor = info.RpmSensorId is not null;
    }

    public string Id { get; }

    public string Name { get; }

    public string DeviceName { get; }

    public bool CanControl { get; }

    /// <summary>有轉速計（RPM）。Minisforum EC 的風扇只有轉速表百分比，沒有轉速計。</summary>
    public bool HasRpmSensor { get; }

    /// <summary>工作週期未知時（例如 EC 讀值與轉速矛盾）只顯示轉速。</summary>
    public bool HasDuty => Duty is not null;

    /// <summary>沒有轉速計的風扇只顯示百分比；兩者都沒有時才顯示「-- RPM」。</summary>
    public bool ShowRpm => HasRpmSensor || !HasDuty;

    public bool ShowSeparator => ShowRpm && HasDuty;

    public void Update(EngineSnapshot snapshot)
    {
        var state = snapshot.Fans.FirstOrDefault(f => f.FanId == Id);
        if (state is null)
        {
            return;
        }

        Rpm = state.Rpm;
        Duty = state.DutyPercent ?? state.CommandedPercent;
        ModeText = !CanControl ? "僅監控" : state.Emergency ? "全速保護" : Ui.ModeName(state.Mode);
        ModeTone = !CanControl ? Tone.Mute : Ui.ModeTone(state.Mode, state.Controlled, state.Emergency);
        Accent = state.Emergency ? Ui.LimitColor : state.Mode == FanControlMode.Smart && state.Controlled ? Ui.DemandColor : Ui.CoreColor;
        Status = state.Error ?? state.Status;
    }
}

/// <summary>智慧控溫的即時決策（哪個溫度在主導這個風扇）。</summary>
public sealed partial class DecisionViewModel : ObservableObject
{
    [ObservableProperty]
    private string _constraint = string.Empty;

    [ObservableProperty]
    private double? _temperature;

    [ObservableProperty]
    private double _target;

    [ObservableProperty]
    private double? _predicted;

    [ObservableProperty]
    private double? _demand;

    [ObservableProperty]
    private Tone _tone = Tone.Teal;

    [ObservableProperty]
    private string _note = string.Empty;

    public DecisionViewModel(string fanId, string fanName)
    {
        FanId = fanId;
        FanName = fanName;
    }

    public string FanId { get; }

    public string FanName { get; }

    public void Update(FanState state)
    {
        var smart = state.Smart!;
        var governing = smart.Constraints.FirstOrDefault(c => c.Governing)
                        ?? smart.Constraints.Where(c => !c.Stale).OrderByDescending(c => c.Need).FirstOrDefault();
        Constraint = governing?.Name ?? "--";
        Temperature = governing?.Temperature;
        Target = governing?.Target ?? 0;
        Predicted = governing?.Predicted;
        Demand = state.DemandPercent ?? smart.Demand;
        Tone = state.Emergency ? Tone.Red
            : governing?.Temperature > governing?.Target + 1 ? Tone.Amber
            : Tone.Teal;
        Note = state.Emergency ? "臨界保護"
            : smart.Saturated ? "已達轉速上限"
            : governing is { Correction: >= 0.5 } ? $"模型修正 +{governing.Correction:0.0}°C" // 實測比模型熱：模型已依實測修正
            : governing is null or { ModelSamples: 0 } ? "先驗模型"
            : governing.ModelConfidence < 0.05 ? "模型學習中" // 已有樣本但還不足以採信，避免顯示「模型 0%」
            : $"模型 {governing.ModelConfidence:P0}";
    }
}

/// <summary>一則警示。</summary>
public sealed partial class AlertViewModel : ObservableObject
{
    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _message = string.Empty;

    [ObservableProperty]
    private Tone _tone = Tone.Cyan;

    public AlertViewModel(string key)
    {
        Key = key;
    }

    public string Key { get; }

    public void Update(EngineAlert alert)
    {
        Title = alert.Title;
        Message = alert.Message;
        Tone = Ui.SeverityTone(alert.Severity);
    }
}

using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanCenter.App.Controls;
using FanCenter.App.Infrastructure;
using FanCenter.Core.Config;
using FanCenter.Core.Control;
using FanCenter.Core.Engine;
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

    // ───────────────────────────── 設定 ─────────────────────────────

    public void ApplyConfig(AppConfig config, bool reload)
    {
        _config = config;
        foreach (var gauge in GpuCards.SelectMany(c => c.Gauges).Concat(CpuCard?.Gauges ?? Enumerable.Empty<GaugeViewModel>()))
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

        foreach (var card in GpuCards.Concat(CpuCard is null ? Enumerable.Empty<DeviceCardViewModel>() : new[] { CpuCard }))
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

                var id = gauge.SensorIds.FirstOrDefault(i => snapshot.Value(i) is not null) ?? gauge.SensorIds[0];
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

        var head = SmartActive ? $"FanCenter · 智慧控溫（{Ui.ProfileName(Profile)}）" : "FanCenter";
        return parts.Count == 0 ? head : head + "\n" + string.Join(" · ", parts);
    }
}

public readonly record struct MetricValue(string Text, string Detail = "", double? Bar = null, double BarMax = 100, double? Marker = null);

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

    public ObservableCollection<GaugeViewModel> Gauges { get; } = new();

    public ObservableCollection<MetricViewModel> Metrics { get; } = new();

    public Func<EngineSnapshot, CardStatus>? StatusReader { get; set; }

    /// <summary>GPU 的 PnP 電源狀態感測器（0＝D0 … 3＝D3）；沒有則為 null。</summary>
    public string? PowerStateSensorId { get; set; }

    /// <summary>裝置處於 D3 休眠（FanCenter 不查詢它，溫度等數值都已過期）。</summary>
    public bool IsSleeping(EngineSnapshot snapshot) => PowerStateSensorId is { } id && snapshot.Value(id) is >= 2.5;

    public void Update(EngineSnapshot snapshot)
    {
        Sleeping = IsSleeping(snapshot);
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

    /// <summary>候選感測器（依優先順序，取第一個有數值的）。</summary>
    public IReadOnlyList<string> SensorIds { get; }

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

    public void Update(EngineSnapshot snapshot)
    {
        var v = _read(snapshot);
        Text = v.Text;
        Detail = v.Detail;
        Bar = v.Bar;
        BarMax = v.BarMax;
        Marker = v.Marker;
    }
}

/// <summary>總覽的風扇小卡。</summary>
public sealed partial class FanTileViewModel : ObservableObject
{
    [ObservableProperty]
    private double? _rpm;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDuty))]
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
    }

    public string Id { get; }

    public string Name { get; }

    public string DeviceName { get; }

    public bool CanControl { get; }

    /// <summary>工作週期未知時（例如 EC 讀值與轉速矛盾）只顯示轉速。</summary>
    public bool HasDuty => Duty is not null;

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

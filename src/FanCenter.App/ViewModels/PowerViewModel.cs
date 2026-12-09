using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FanCenter.App.Controls;
using FanCenter.App.Infrastructure;
using FanCenter.Core.Config;
using FanCenter.Core.Engine;

namespace FanCenter.App.ViewModels;

/// <summary>功耗頁：可調功耗上限的裝置與效能模式。</summary>
public sealed partial class PowerViewModel : ObservableObject, IPage
{
    private readonly AppHost _host;

    public PowerViewModel(AppHost host)
    {
        _host = host;
    }

    public ObservableCollection<PowerLimitItemViewModel> Limits { get; } = new();

    public ObservableCollection<PowerModeItemViewModel> Modes { get; } = new();

    public bool HasLimits => Limits.Count > 0;

    public bool HasModes => Modes.Count > 0;

    public bool IsEmpty => Limits.Count == 0 && Modes.Count == 0;

    public void Rebuild(HardwareLayout layout, AppConfig config)
    {
        Limits.Clear();
        Modes.Clear();
        foreach (var device in Ui.DisplayOrder(layout.Devices))
        {
            foreach (var limit in device.PowerLimits)
            {
                Limits.Add(new PowerLimitItemViewModel(_host, limit, Ui.ShortDevice(device.Name)));
            }

            foreach (var mode in device.PowerModes)
            {
                Modes.Add(new PowerModeItemViewModel(_host, mode, Ui.ShortDevice(device.Name)));
            }
        }

        ApplyConfig(config, reload: true);
        OnPropertyChanged(nameof(HasLimits));
        OnPropertyChanged(nameof(HasModes));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void ApplyConfig(AppConfig config, bool reload)
    {
        if (!reload)
        {
            return;
        }

        foreach (var item in Limits)
        {
            item.Load(config);
        }

        foreach (var item in Modes)
        {
            item.Load(config);
        }
    }

    public void Update(EngineSnapshot snapshot)
    {
        foreach (var item in Limits)
        {
            item.Update(snapshot);
        }

        foreach (var item in Modes)
        {
            item.Update(snapshot);
        }
    }
}

/// <summary>一個功耗上限通道（例如 NVIDIA 功耗牆）。</summary>
public sealed partial class PowerLimitItemViewModel : ObservableObject
{
    private readonly AppHost _host;
    private bool _loading;

    [ObservableProperty]
    private PowerLimitMode _mode;

    [ObservableProperty]
    private double _limitWatts;

    [ObservableProperty]
    private double _smartMinWatts;

    [ObservableProperty]
    private double _smartBand = 1.5;

    [ObservableProperty]
    private double? _draw;

    [ObservableProperty]
    private double? _currentLimit;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private string _stateText = string.Empty;

    [ObservableProperty]
    private Tone _stateTone = Tone.Mute;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private IReadOnlyList<ChartSeries> _chartSeries = Array.Empty<ChartSeries>();

    [ObservableProperty]
    private DateTime _chartNow = DateTime.MinValue;

    public PowerLimitItemViewModel(AppHost host, PowerLimitInfo info, string deviceName)
    {
        _host = host;
        Info = info;
        DeviceName = deviceName;
    }

    public PowerLimitInfo Info { get; }

    public string Id => Info.Id;

    public string Name => Info.Name;

    public string DeviceName { get; }

    public bool CanControl => Info.CanControl;

    public double MinWatts => Info.MinWatts;

    public double MaxWatts => Info.MaxWatts;

    public string RangeText => $"可調範圍 {Info.MinWatts:0}–{Info.MaxWatts:0} W · 預設 {Info.DefaultWatts:0} W"
                               + (Info.StartupWatts is double s && Math.Abs(s - Info.DefaultWatts) >= 1 ? $" · 啟動時 {s:0} W" : string.Empty);

    public string ModeDescription => Mode switch
    {
        PowerLimitMode.Manual => "固定功耗上限。結束程式時還原為啟動時的值（可在設定中關閉）。",
        PowerLimitMode.Smart => "平時維持上限；當這張卡的智慧控溫風扇已到上限、溫度仍高於目標時，依熱模型微幅降低功耗，溫度回落後逐步恢復。",
        _ => "不調整，維持目前的硬體設定。",
    };

    public string LimitLabel => Mode == PowerLimitMode.Smart ? "上限（平時維持）" : "固定上限";

    partial void OnModeChanged(PowerLimitMode value)
    {
        OnPropertyChanged(nameof(ModeDescription));
        OnPropertyChanged(nameof(LimitLabel));
        Edit(pc => pc.Mode = value);
    }

    partial void OnLimitWattsChanged(double value)
    {
        if (!_loading && SmartMinWatts > value)
        {
            SmartMinWatts = value;
        }

        Edit(pc => pc.LimitWatts = Math.Round(value));
    }

    partial void OnSmartMinWattsChanged(double value)
    {
        if (!_loading && value > LimitWatts)
        {
            LimitWatts = value;
        }

        Edit(pc => pc.SmartMinWatts = Math.Round(value));
    }

    partial void OnSmartBandChanged(double value) => Edit(pc => pc.SmartBand = Math.Round(value, 1));

    private void Edit(Action<PowerLimitConfig> change)
    {
        if (_loading)
        {
            return;
        }

        var id = Id;
        _host.Mutate((c, _) =>
        {
            if (!c.PowerLimits.TryGetValue(id, out var pc))
            {
                pc = new PowerLimitConfig();
                c.PowerLimits[id] = pc;
            }

            change(pc);
        });
    }

    public void Load(AppConfig config)
    {
        _loading = true;
        try
        {
            var pc = config.PowerLimits.GetValueOrDefault(Id);
            Mode = pc?.Mode ?? PowerLimitMode.Unmanaged;
            LimitWatts = Math.Clamp(pc?.LimitWatts ?? Info.DefaultWatts, Info.MinWatts, Info.MaxWatts);
            SmartMinWatts = Math.Clamp(pc?.SmartMinWatts ?? Math.Round(Info.DefaultWatts * 0.65), Info.MinWatts, LimitWatts);
            SmartBand = pc?.SmartBand ?? 1.5;
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(nameof(ModeDescription));
    }

    public void Update(EngineSnapshot snapshot)
    {
        var state = snapshot.PowerLimits.FirstOrDefault(p => p.ChannelId == Id);
        if (state is null)
        {
            return;
        }

        Draw = state.DrawWatts ?? snapshot.Value(Info.PowerSensorId);
        CurrentLimit = state.LimitWatts;
        Status = state.Status;
        Error = state.Error;
        (StateText, StateTone) = state switch
        {
            { Error: not null } => ("錯誤", Tone.Red),
            { Throttling: true } => ($"調節中 · {state.GoverningName}", Tone.Amber),
            { Mode: PowerLimitMode.Smart } => ("智慧待命", Tone.Teal),
            { Mode: PowerLimitMode.Manual, Owned: true } => ("固定上限", Tone.Cyan),
            _ when !CanControl => ("不支援調整", Tone.Mute),
            _ => ("未管理", Tone.Mute),
        };

        var since = snapshot.TimeUtc.AddSeconds(-305);
        ChartSeries = new List<ChartSeries>
        {
            new("功耗", Ui.PowerColor, _host.History.Get(Info.PowerSensorId, since), Fill: true, Unit: " W"),
            new("上限", Ui.LimitColor, _host.History.Get(HistoryBuffer.LimitKey(Id), since), Dashed: true, Unit: " W"),
        };
        ChartNow = snapshot.TimeUtc;
    }
}

/// <summary>一個效能模式通道（例如 CPU 加速策略、筆電效能模式）。</summary>
public sealed partial class PowerModeItemViewModel : ObservableObject
{
    private readonly AppHost _host;
    private bool _loading;

    [ObservableProperty]
    private string _currentText = "--";

    [ObservableProperty]
    private bool _managed;

    [ObservableProperty]
    private string? _error;

    public PowerModeItemViewModel(AppHost host, PowerModeInfo info, string deviceName)
    {
        _host = host;
        Info = info;
        DeviceName = deviceName;
        Options.Add(new PowerModeOptionViewModel(this, null, "不管理", "維持目前設定，不由 FanCenter 切換"));
        foreach (var option in info.Options)
        {
            Options.Add(new PowerModeOptionViewModel(this, option.Key, option.Name, option.Description));
        }
    }

    public PowerModeInfo Info { get; }

    public string Id => Info.Id;

    public string Name => Info.Name;

    public string DeviceName { get; }

    public bool CanControl => Info.CanControl;

    public string Description => Info.Description ?? string.Empty;

    /// <summary>無法切換時的原因與開啟方式；可切換時為 null（不顯示提示）。</summary>
    public string? ReadOnlyReason => CanControl ? null : Info.ReadOnlyReason ?? "此裝置不支援由軟體切換模式，只顯示目前的模式。";

    public ObservableCollection<PowerModeOptionViewModel> Options { get; } = new();

    internal void Select(string? key)
    {
        if (_loading)
        {
            return;
        }

        var id = Id;
        _host.Mutate((c, _) =>
        {
            if (key is null)
            {
                c.PowerModes.Remove(id);
            }
            else
            {
                c.PowerModes[id] = key;
            }
        });
    }

    public void Load(AppConfig config)
    {
        _loading = true;
        try
        {
            var desired = config.PowerModes.GetValueOrDefault(Id);
            foreach (var option in Options)
            {
                option.IsSelected = option.Key == desired;
            }
        }
        finally
        {
            _loading = false;
        }
    }

    public void Update(EngineSnapshot snapshot)
    {
        var state = snapshot.PowerModes.FirstOrDefault(m => m.ChannelId == Id);
        if (state is null)
        {
            return;
        }

        CurrentText = Info.Options.FirstOrDefault(o => o.Key == state.CurrentKey)?.Name ?? state.CurrentKey ?? "--";
        Managed = state.Managed;
        Error = state.Error;
        foreach (var option in Options)
        {
            option.IsCurrent = option.Key is not null && option.Key == state.CurrentKey;
        }
    }
}

public sealed partial class PowerModeOptionViewModel : ObservableObject
{
    private readonly PowerModeItemViewModel _owner;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isCurrent;

    public PowerModeOptionViewModel(PowerModeItemViewModel owner, string? key, string name, string? description)
    {
        _owner = owner;
        Key = key;
        Name = name;
        Description = description ?? string.Empty;
    }

    public string? Key { get; }

    public string Name { get; }

    public string Description { get; }

    /// <summary>RadioButton 群組名稱（每個通道獨立）。</summary>
    public string Group => "mode:" + _owner.Id;

    partial void OnIsSelectedChanged(bool value)
    {
        if (value)
        {
            _owner.Select(Key);
        }
    }
}

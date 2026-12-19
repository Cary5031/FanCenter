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
using FanCenter.Core.Model;

namespace FanCenter.App.ViewModels;

/// <summary>風扇頁：左側風扇清單，右側選取風扇的控制設定。</summary>
public sealed partial class FansViewModel : ObservableObject, IPage
{
    private readonly AppHost _host;
    private readonly Dictionary<string, FanSyncViewModel> _syncs = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private FanItemViewModel? _selected;

    public FansViewModel(AppHost host)
    {
        _host = host;
    }

    public ObservableCollection<FanItemViewModel> Items { get; } = new();

    public bool HasFans => Items.Count > 0;

    /// <summary>預設選取名稱包含此字串的風扇（命令列 --fan）。</summary>
    public string? PreferredFan { get; init; }

    public void Rebuild(HardwareLayout layout, AppConfig config)
    {
        var previous = Selected?.Id;
        Items.Clear();
        var temperatures = layout.Sensors
            .Where(s => s.Kind == SensorKind.Temperature)
            .Select(s => new SensorOption(s.Id, $"{Ui.ShortDevice(layout.FindDevice(s.DeviceId)?.Name ?? string.Empty)} · {(s.Role != SensorRole.None ? Ui.RoleShort(s.Role) : s.Name)}"))
            .ToList();

        // 雙風扇同步：筆電上兩個以上可控風扇共用散熱模組（與控制引擎的分組方式一致）
        _syncs.Clear();
        foreach (var device in layout.Devices.Where(d => d.Kind == DeviceKind.Laptop && d.Fans.Count(f => f.CanControl) >= 2))
        {
            var sync = new FanSyncViewModel(_host, device.Id);
            sync.Load(config);
            _syncs[device.Id] = sync;
        }

        foreach (var fan in layout.Fans)
        {
            var sync = fan.CanControl ? _syncs.GetValueOrDefault(fan.DeviceId) : null;
            var item = new FanItemViewModel(_host, fan, layout, temperatures, sync);
            item.Load(config);
            Items.Add(item);
        }

        Selected = Items.FirstOrDefault(i => i.Id == previous)
                   ?? (PreferredFan is { Length: > 0 } wanted
                       ? Items.FirstOrDefault(i => $"{i.DeviceName} {i.Name}".Contains(wanted, StringComparison.OrdinalIgnoreCase))
                       : null)
                   ?? Items.FirstOrDefault(i => i.CanControl)
                   ?? Items.FirstOrDefault();
        OnPropertyChanged(nameof(HasFans));
    }

    public void ApplyConfig(AppConfig config, bool reload)
    {
        if (!reload)
        {
            return;
        }

        foreach (var item in Items)
        {
            item.Load(config);
        }

        foreach (var sync in _syncs.Values)
        {
            sync.Load(config);
        }
    }

    public void Update(EngineSnapshot snapshot)
    {
        foreach (var item in Items)
        {
            item.Update(snapshot);
        }

        foreach (var sync in _syncs.Values)
        {
            sync.Update(snapshot);
        }

        Selected?.UpdateChart(snapshot);
    }
}

/// <summary>一個風扇：即時狀態與可編輯的設定。</summary>
public sealed partial class FanItemViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly DeviceInfo? _device;
    private bool _loading;

    // ── 即時 ──
    [ObservableProperty]
    private double? _rpm;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDuty))]
    [NotifyPropertyChangedFor(nameof(ShowRpm))]
    private double? _duty;

    [ObservableProperty]
    private double? _demand;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private bool _controlled;

    [ObservableProperty]
    private bool _emergency;

    [ObservableProperty]
    private string _liveModeText = "自動";

    [ObservableProperty]
    private Tone _liveModeTone = Tone.Mute;

    [ObservableProperty]
    private Color _accent = Ui.CoreColor;

    [ObservableProperty]
    private double? _curveInput;

    [ObservableProperty]
    private double? _feedforward;

    [ObservableProperty]
    private double? _feedback;

    [ObservableProperty]
    private bool _saturated;

    [ObservableProperty]
    private IReadOnlyList<ChartSeries> _chartSeries = Array.Empty<ChartSeries>();

    [ObservableProperty]
    private DateTime _chartNow = DateTime.MinValue;

    // ── 設定 ──
    [ObservableProperty]
    private FanControlMode _mode;

    [ObservableProperty]
    private double _manualPercent = 50;

    [ObservableProperty]
    private double _minPercent;

    [ObservableProperty]
    private double _maxPercent = 100;

    [ObservableProperty]
    private IReadOnlyList<CurvePoint>? _curvePoints;

    [ObservableProperty]
    private SensorOption? _curveSensor;

    [ObservableProperty]
    private double _hysteresis = 3;

    [ObservableProperty]
    private AcousticProfile _profile = AcousticProfile.Balanced;

    [ObservableProperty]
    private bool _heatLoadAssist;

    public FanItemViewModel(AppHost host, FanInfo info, HardwareLayout layout, IReadOnlyList<SensorOption> temperatureSensors, FanSyncViewModel? sync = null)
    {
        _host = host;
        Info = info;
        Sync = sync;
        _device = layout.FindDevice(info.DeviceId);
        DeviceName = _device is null ? string.Empty : Ui.ShortDevice(_device.Name);
        HardwareMin = info.AllowsZero ? 0 : info.MinPercent;
        HardwareMax = Math.Max(HardwareMin, info.MaxPercent);
        TemperatureSensors = temperatureSensors;
        _coolingSensors = CoolingSensors(info, layout);
    }

    private readonly IReadOnlyList<(string Id, string Name, Color Color)> _coolingSensors;

    /// <summary>
    /// 宣告了冷卻對象的風扇（例如 EC 副風扇顧記憶體與 SSD）在自動／手動模式時，趨勢圖畫它負責的溫度，
    /// 而不是所在裝置（主機板）上的溫度。記憶體模組、SSD 每個一條線，其餘角色取最好的一個。
    /// </summary>
    private static IReadOnlyList<(string Id, string Name, Color Color)> CoolingSensors(FanInfo info, HardwareLayout layout)
    {
        var list = new List<(string Id, string Name, Color Color)>();
        foreach (var role in info.CoolingRoles ?? Array.Empty<SensorRole>())
        {
            var sensors = layout.Devices
                .OrderBy(d => d.Kind == DeviceKind.Cpu ? 0 : 1)
                .Select(d => d.Role(role))
                .OfType<SensorInfo>()
                .ToList();
            if (role is SensorRole.MemoryModuleTemperature or SensorRole.StorageTemperature)
            {
                var ordered = sensors.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
                for (var i = 0; i < ordered.Count; i++)
                {
                    var name = role == SensorRole.MemoryModuleTemperature ? ordered[i].Name : ordered.Count > 1 ? $"SSD {i + 1}" : "SSD";
                    var color = Ui.RoleColor(role);
                    list.Add((ordered[i].Id, name, i % 2 == 0 ? color : Color.FromRgb((byte)((color.R + 255) / 2), (byte)((color.G + 255) / 2), (byte)((color.B + 255) / 2))));
                }
            }
            else if (sensors.FirstOrDefault() is { } best)
            {
                list.Add((best.Id, Ui.RoleShort(role), Ui.RoleColor(role)));
            }
        }

        return list.Take(4).ToList();
    }

    public FanInfo Info { get; }

    /// <summary>所在散熱模組的雙風扇同步（不屬於任何同步組時為 null）。</summary>
    public FanSyncViewModel? Sync { get; }

    public string Id => Info.Id;

    public string Name => Info.Name;

    public string DeviceName { get; }

    public bool CanControl => Info.CanControl;

    /// <summary>無法控制時的說明（provider 有提供原因就用它，例如另一套溫控程式正在控制）。</summary>
    public string ReadOnlyText => Info.ReadOnlyReason ?? "此風扇只能監控轉速：硬體沒有提供軟體控制介面（或尚未在設定中啟用實驗性控制）。";

    /// <summary>工作週期未知時（例如 EC 讀值與轉速矛盾）不顯示百分比標籤。</summary>
    public bool HasDuty => Duty is not null;

    /// <summary>沒有轉速計的風扇（例如 Minisforum EC 只有轉速表）不顯示「-- RPM」；兩者都沒有時才顯示。</summary>
    public bool ShowRpm => Info.RpmSensorId is not null || !HasDuty;

    public double HardwareMin { get; }

    public double HardwareMax { get; }

    public string HardwareRangeText => Info.AllowsZero
        ? $"硬體範圍 0（停轉）或 {Math.Max(1, Info.MinPercent):0}–{HardwareMax:0}%"
        : $"硬體範圍 {HardwareMin:0}–{HardwareMax:0}%";

    public IReadOnlyList<SensorOption> TemperatureSensors { get; }

    public ObservableCollection<ConstraintViewModel> Constraints { get; } = new();

    public string ModeDescription => Mode switch
    {
        FanControlMode.Manual => "固定轉速。溫度達硬體極限時仍會強制全速。",
        FanControlMode.Curve => "依單一溫度感測器的曲線決定轉速，降溫時有遲滯避免來回切換。",
        FanControlMode.Smart => "多個溫度條件同時預測與前饋，取最需要散熱的條件決定轉速；模型會持續學習這台機器的散熱特性。",
        _ when Info.FailsafePercent is not null =>
            "交還硬體的原廠自動控制（BIOS 風扇表）。原廠控制顧不到這顆風扇負責的溫度（例如記憶體模組），所以溫度到達極限時 FanCenter 仍會暫時接手全速，降溫後再交還；建議改用智慧控溫。",
        _ => "交還硬體／驅動程式的原廠自動控制。",
    };

    // ───────────────────────────── 設定變更 → 引擎 ─────────────────────────────

    partial void OnModeChanged(FanControlMode value)
    {
        OnPropertyChanged(nameof(ModeDescription));
        Edit(fc => fc.Mode = value, reload: value == FanControlMode.Smart);
    }

    partial void OnManualPercentChanged(double value) => Edit(fc => fc.ManualPercent = Math.Round(value));

    partial void OnMinPercentChanged(double value)
    {
        if (!_loading && value > MaxPercent)
        {
            MaxPercent = value;
        }

        Edit(fc => fc.MinPercent = Math.Round(value));
    }

    partial void OnMaxPercentChanged(double value)
    {
        if (!_loading && value < MinPercent)
        {
            MinPercent = value;
        }

        Edit(fc => fc.MaxPercent = Math.Round(value));
    }

    partial void OnCurvePointsChanged(IReadOnlyList<CurvePoint>? value)
    {
        if (value is null)
        {
            return;
        }

        var points = value.OrderBy(p => p.Temperature).ToList();
        Edit(fc => fc.Curve.Points = points);
    }

    partial void OnCurveSensorChanged(SensorOption? value) => Edit(fc => fc.Curve.SensorId = value?.Id);

    partial void OnHysteresisChanged(double value) => Edit(fc => fc.Curve.Hysteresis = Math.Round(value, 1));

    partial void OnProfileChanged(AcousticProfile value) => Edit(fc => ConfigFactory.ApplyProfile(fc.Smart, value), reload: true);

    partial void OnHeatLoadAssistChanged(bool value) => Edit(fc => fc.Smart.HeatLoadAssist = value);

    [RelayCommand]
    private void SetManual(string percent)
    {
        if (double.TryParse(percent, System.Globalization.NumberStyles.Float, Ui.Inv, out var v))
        {
            ManualPercent = Math.Clamp(v, HardwareMin, HardwareMax);
        }
    }

    /// <summary>依目前硬體重新產生預設的智慧控溫條件（保留聲學設定檔）。</summary>
    [RelayCommand]
    private void ResetConstraints()
    {
        var id = Id;
        _host.Mutate(
            (c, r) =>
            {
                if (r.Fans.FirstOrDefault(f => f.Id == id) is not { } fan)
                {
                    return;
                }

                var fc = Ensure(c, r, id);
                fc.Smart.Constraints = ConfigFactory.DefaultConstraints(fan, r, fc.Smart.Profile);
            },
            reload: true);
    }

    [RelayCommand]
    private void ResetCurve() => Edit(fc => fc.Curve.Points = new CurveConfig().Points, reload: true);

    internal void EditConstraint(string sensorId, Action<ThermalConstraintConfig, AcousticProfile> change) =>
        Edit(fc =>
        {
            if (fc.Smart.Constraints.FirstOrDefault(c => string.Equals(c.SensorId, sensorId, StringComparison.OrdinalIgnoreCase)) is { } constraint)
            {
                change(constraint, fc.Smart.Profile);
            }
        });

    private void Edit(Action<FanConfig> change, bool reload = false)
    {
        if (_loading)
        {
            return;
        }

        var id = Id;
        _host.Mutate((c, r) => change(Ensure(c, r, id)), reload);
    }

    private static FanConfig Ensure(AppConfig config, HardwareRegistry registry, string id)
    {
        if (!config.Fans.TryGetValue(id, out var fc))
        {
            var fan = registry.Fans.FirstOrDefault(f => f.Id == id);
            fc = fan is null ? new FanConfig() : ConfigFactory.CreateDefault(fan, registry);
            config.Fans[id] = fc;
        }

        return fc;
    }

    // ───────────────────────────── 設定 → 畫面 ─────────────────────────────

    public void Load(AppConfig config)
    {
        _loading = true;
        try
        {
            var fc = config.Fans.GetValueOrDefault(Id) ?? new FanConfig();
            Mode = fc.Mode;
            ManualPercent = Math.Clamp(fc.ManualPercent, HardwareMin, HardwareMax);
            MinPercent = Math.Clamp(fc.MinPercent, HardwareMin, HardwareMax);
            MaxPercent = Math.Clamp(fc.MaxPercent, MinPercent, HardwareMax);
            CurvePoints = fc.Curve.Points.ToList().AsReadOnly();
            CurveSensor = TemperatureSensors.FirstOrDefault(o => string.Equals(o.Id, fc.Curve.SensorId, StringComparison.OrdinalIgnoreCase));
            Hysteresis = fc.Curve.Hysteresis;
            Profile = fc.Smart.Profile;
            HeatLoadAssist = fc.Smart.HeatLoadAssist;
            Ui.Sync(
                Constraints,
                fc.Smart.Constraints,
                c => c.SensorId,
                c => c.SensorId,
                c => new ConstraintViewModel(this, c),
                (vm, c) => vm.Load(c));
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(nameof(ModeDescription));
    }

    // ───────────────────────────── 即時狀態 ─────────────────────────────

    public void Update(EngineSnapshot snapshot)
    {
        var state = snapshot.Fans.FirstOrDefault(f => f.FanId == Id);
        if (state is null)
        {
            return;
        }

        Rpm = state.Rpm;
        Duty = state.DutyPercent ?? state.CommandedPercent;
        Demand = state.DemandPercent;
        Status = state.Error is { } error ? $"{state.Status}（{error}）" : state.Status;
        Controlled = state.Controlled;
        Emergency = state.Emergency;
        LiveModeText = !CanControl ? "僅監控"
            : state.Emergency ? "全速保護"
            : state.Following ? $"{Ui.ModeName(state.Mode)} · 同步"
            : Ui.ModeName(state.Mode);
        LiveModeTone = !CanControl ? Tone.Mute : Ui.ModeTone(state.Mode, state.Controlled, state.Emergency);
        Accent = state.Emergency ? Ui.LimitColor : state.Mode == FanControlMode.Smart && state.Controlled ? Ui.DemandColor : Ui.CoreColor;
        CurveInput = state.CurveInput;
        Feedforward = state.Smart?.Feedforward;
        Feedback = state.Smart?.Feedback;
        Saturated = state.Smart?.Saturated ?? false;

        foreach (var c in Constraints)
        {
            var status = state.Smart?.Constraints.FirstOrDefault(x => string.Equals(x.SensorId, c.SensorId, StringComparison.OrdinalIgnoreCase));
            c.Update(status, snapshot.Value(c.SensorId));
        }
    }

    public void UpdateChart(EngineSnapshot snapshot)
    {
        var since = snapshot.TimeUtc.AddSeconds(-305);
        var series = new List<ChartSeries>();
        foreach (var (id, name, color) in ChartTemperatures())
        {
            series.Add(new ChartSeries(name, color, _host.History.Get(id, since)));
        }

        if (Info.DutySensorId is not null)
        {
            series.Add(new ChartSeries("轉速", Ui.DutyColor, _host.History.Get(Info.DutySensorId, since), RightAxis: true, Fill: true, Unit: "%"));
        }

        if (Mode is FanControlMode.Smart or FanControlMode.Curve)
        {
            series.Add(new ChartSeries("需求", Ui.DemandColor, _host.History.Get(HistoryBuffer.DemandKey(Id), since), RightAxis: true, Dashed: true, Unit: "%"));
        }

        ChartSeries = series;
        ChartNow = snapshot.TimeUtc;
    }

    private IEnumerable<(string Id, string Name, Color Color)> ChartTemperatures()
    {
        switch (Mode)
        {
            case FanControlMode.Smart:
                foreach (var c in Constraints.Where(c => c.Enabled).Take(4))
                {
                    yield return (c.SensorId, c.ShortName, c.Accent);
                }

                yield break;

            case FanControlMode.Curve when CurveSensor is not null:
                yield return (CurveSensor.Id, "曲線輸入", Ui.CoreColor);
                yield break;
        }

        if (_coolingSensors.Count > 0)
        {
            foreach (var sensor in _coolingSensors)
            {
                yield return sensor;
            }

            yield break;
        }

        if (_device is null)
        {
            yield break;
        }

        foreach (var role in new[] { SensorRole.GpuHotSpotTemperature, SensorRole.GpuMemoryTemperature, SensorRole.GpuCoreTemperature, SensorRole.CpuTemperature })
        {
            if (_device.Role(role) is { } sensor)
            {
                yield return (sensor.Id, Ui.RoleShort(role), Ui.RoleColor(role));
            }
        }
    }
}

/// <summary>智慧控溫的一個溫度條件。</summary>
public sealed partial class ConstraintViewModel : ObservableObject
{
    private readonly FanItemViewModel _owner;
    private bool _loading;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private double _target;

    [ObservableProperty]
    private double _critical;

    [ObservableProperty]
    private bool _usesModel;

    [ObservableProperty]
    private double? _temperature;

    [ObservableProperty]
    private double? _predicted;

    [ObservableProperty]
    private double? _steadyState;

    [ObservableProperty]
    private double? _demand;

    [ObservableProperty]
    private double _confidence;

    [ObservableProperty]
    private string _modelText = string.Empty;

    [ObservableProperty]
    private bool _governing;

    [ObservableProperty]
    private bool _stale;

    [ObservableProperty]
    private Tone _stateTone = Tone.Mute;

    public ConstraintViewModel(FanItemViewModel owner, ThermalConstraintConfig config)
    {
        _owner = owner;
        SensorId = config.SensorId;
        Role = config.Role;
        Name = config.Label ?? config.SensorId;
        ShortName = Ui.RoleShort(config.Role) is { Length: > 0 } s && config.Role != SensorRole.None ? s : Name;
        Accent = Ui.RoleColor(config.Role);
        Load(config);
    }

    public string SensorId { get; }

    public SensorRole Role { get; }

    public string Name { get; }

    public string ShortName { get; }

    public Color Accent { get; }

    public double TargetMinimum => Math.Round(Critical - 30);

    public double TargetMaximum => Math.Round(Critical - 1);

    partial void OnEnabledChanged(bool value)
    {
        if (!_loading)
        {
            _owner.EditConstraint(SensorId, (c, _) => c.Enabled = value);
        }
    }

    partial void OnTargetChanged(double value)
    {
        if (!_loading)
        {
            var target = Math.Round(value);
            _owner.EditConstraint(SensorId, (c, profile) => ConfigFactory.SetTarget(c, target, profile));
        }
    }

    partial void OnCriticalChanged(double value)
    {
        OnPropertyChanged(nameof(TargetMinimum));
        OnPropertyChanged(nameof(TargetMaximum));
    }

    public void Load(ThermalConstraintConfig config)
    {
        _loading = true;
        try
        {
            Critical = config.Critical;
            Target = config.Target;
            Enabled = config.Enabled;
            UsesModel = config.UseModel;
        }
        finally
        {
            _loading = false;
        }
    }

    public void Update(ConstraintStatus? status, double? temperature)
    {
        Temperature = status?.Temperature ?? temperature;
        Predicted = status?.Predicted;
        SteadyState = status?.SteadyState;
        Demand = status?.Demand;
        Confidence = status?.ModelConfidence ?? 0;
        Governing = status?.Governing ?? false;
        Stale = status?.Stale ?? false;
        var corrected = status is { Correction: >= 0.5 } ? $" · 實測修正 +{status.Correction:0.0}°C" : string.Empty;
        ModelText = !UsesModel ? "輔助條件（不使用模型）"
            : status is null ? "--"
            : status.ModelSamples == 0 ? $"先驗模型 · 等待穩態資料{corrected}"
            : $"已學習 {status.ModelSamples} 筆 · 可信度 {status.ModelConfidence:P0}{corrected}";
        StateTone = Stale ? Tone.Mute
            : Temperature >= Critical ? Tone.Red
            : Temperature > Target + 0.5 ? Tone.Amber
            : Governing ? Tone.Teal
            : Tone.Cyan;
    }
}

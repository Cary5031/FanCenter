using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanCenter.App.Infrastructure;
using FanCenter.Core.Config;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.Nvidia;
using FanCenter.Core.Model;

namespace FanCenter.App.ViewModels;

/// <summary>感測器頁：依裝置分組列出所有感測器，可篩選、可停用裝置輪詢。</summary>
public sealed partial class SensorsViewModel : ObservableObject, IPage
{
    private readonly AppHost _host;

    [ObservableProperty]
    private string _filter = string.Empty;

    [ObservableProperty]
    private int _sensorCount;

    [ObservableProperty]
    private int _visibleCount;

    /// <summary>隱藏從啟動到現在都沒有回報過數值的感測器（例如缺少驅動而讀不到的 CPU 核心溫度）。</summary>
    [ObservableProperty]
    private bool _hideEmpty = true;

    [ObservableProperty]
    private string _hiddenText = string.Empty;

    public SensorsViewModel(AppHost host)
    {
        _host = host;
    }

    public ObservableCollection<SensorGroupViewModel> Groups { get; } = new();

    partial void OnFilterChanged(string value) => ApplyFilter();

    partial void OnHideEmptyChanged(bool value) => ApplyFilter();

    [RelayCommand]
    private void ResetMinMax() => _host.Engine.ResetMinMax();

    public void Rebuild(HardwareLayout layout, AppConfig config)
    {
        Groups.Clear();
        // 分組順序與總覽一致：GPU 在前，可控制的卡排最前
        foreach (var device in Ui.DisplayOrder(layout.Devices.Where(d => d.Sensors.Count > 0)))
        {
            var group = new SensorGroupViewModel(_host, device);
            foreach (var sensor in device.Sensors.OrderBy(s => s.Kind).ThenBy(s => s.Role == SensorRole.None).ThenBy(s => s.Name, StringComparer.CurrentCulture))
            {
                group.Rows.Add(new SensorRowViewModel(sensor));
            }

            Groups.Add(group);
        }

        SensorCount = Groups.Sum(g => g.Rows.Count);
        ApplyConfig(config, reload: true);
        ApplyFilter();
    }

    public void ApplyConfig(AppConfig config, bool reload)
    {
        foreach (var group in Groups)
        {
            group.Load(config);
        }
    }

    public void Update(EngineSnapshot snapshot)
    {
        // 先標記第一次有數值的感測器（之後就一直顯示，重設最小／最大值也不會再藏起來），再更新可見的列
        var appeared = false;
        foreach (var row in Groups.SelectMany(g => g.Rows))
        {
            if (!row.EverHadValue && snapshot.Sensors.GetValueOrDefault(row.Id)?.Max is not null)
            {
                row.EverHadValue = true;
                appeared = true;
            }
        }

        if (appeared)
        {
            ApplyFilter();
        }

        foreach (var group in Groups)
        {
            if (!group.IsVisible)
            {
                continue;
            }

            foreach (var row in group.Rows)
            {
                if (row.IsVisible)
                {
                    row.Update(snapshot.Sensors.GetValueOrDefault(row.Id));
                }
            }
        }
    }

    private void ApplyFilter()
    {
        var words = Filter.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var visible = 0;
        var hidden = 0;
        foreach (var group in Groups)
        {
            var any = false;
            foreach (var row in group.Rows)
            {
                var text = $"{group.Name} {row.Name} {row.RoleText} {row.KindText} {row.Source}";
                var matches = words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
                var empty = HideEmpty && !row.EverHadValue;
                hidden += matches && empty ? 1 : 0;
                row.IsVisible = matches && !empty;
                any |= row.IsVisible;
                visible += row.IsVisible ? 1 : 0;
            }

            group.IsVisible = any;
        }

        VisibleCount = visible;
        HiddenText = hidden > 0 ? $"· 已隱藏 {hidden} 個沒有資料的感測器" : string.Empty;
    }
}

public sealed partial class SensorGroupViewModel : ObservableObject
{
    private readonly AppHost _host;
    private bool _loading;

    [ObservableProperty]
    private bool _pollingEnabled = true;

    [ObservableProperty]
    private bool _isVisible = true;

    public SensorGroupViewModel(AppHost host, DeviceInfo device)
    {
        _host = host;
        DeviceId = device.Id;
        Name = device.Name;
        Code = Ui.KindCode(device.Kind);
        KindText = Ui.KindName(device.Kind);
        Detail = device.Detail ?? string.Empty;
    }

    public string DeviceId { get; }

    public string Name { get; }

    public string Code { get; }

    public string KindText { get; }

    public string Detail { get; }

    public ObservableCollection<SensorRowViewModel> Rows { get; } = new();

    partial void OnPollingEnabledChanged(bool value)
    {
        if (_loading)
        {
            return;
        }

        var id = DeviceId;
        _host.Mutate((c, _) =>
        {
            c.DisabledDevices.RemoveAll(d => string.Equals(d, id, StringComparison.OrdinalIgnoreCase));
            if (!value)
            {
                c.DisabledDevices.Add(id);
            }
        });
    }

    public void Load(AppConfig config)
    {
        _loading = true;
        try
        {
            PollingEnabled = !config.DisabledDevices.Contains(DeviceId, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _loading = false;
        }
    }
}

public sealed partial class SensorRowViewModel : ObservableObject
{
    private readonly SensorInfo _info;

    [ObservableProperty]
    private string _valueText = "--";

    [ObservableProperty]
    private string _minText = string.Empty;

    [ObservableProperty]
    private string _maxText = string.Empty;

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private bool _hasValue;

    /// <summary>自啟動以來曾經回報過數值。</summary>
    public bool EverHadValue { get; set; }

    public SensorRowViewModel(SensorInfo info)
    {
        _info = info;
    }

    public string Id => _info.Id;

    public string Name => _info.Name;

    /// <summary>狀態類感測器（降頻原因位元、電源狀態、UPS 供電來源）：沒有單位，最小／最大值也沒有意義。</summary>
    private bool IsCategorical => _info.Role is SensorRole.GpuThrottleReasons or SensorRole.GpuPowerState or SensorRole.UpsAcPresent
        or SensorRole.UpsOverload or SensorRole.UpsAvr;

    public string Unit => IsCategorical ? string.Empty : _info.Unit;

    public string Source => _info.Source;

    public string RoleText => SensorRoleNames.Of(_info.Role);

    public bool HasRole => _info.Role != SensorRole.None;

    public string KindText => _info.Kind switch
    {
        SensorKind.Temperature => "溫度",
        SensorKind.Fan => "轉速",
        SensorKind.Control => "控制",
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

    public void Update(SensorSample? sample)
    {
        HasValue = sample?.Value is not null;
        ValueText = Format(sample?.Value);
        MinText = IsCategorical ? string.Empty : Format(sample?.Min);
        MaxText = IsCategorical ? string.Empty : Format(sample?.Max);
    }

    private string Format(double? value)
    {
        if (value is not double v)
        {
            return "--";
        }

        if (_info.Role == SensorRole.GpuThrottleReasons)
        {
            return v >= 0 ? GpuThrottleReasonText.Describe((ulong)v) : "--";
        }

        if (_info.Role == SensorRole.GpuPowerState)
        {
            return Ui.PowerStateText(v);
        }

        if (_info.Role == SensorRole.UpsOverload)
        {
            return v >= 0.5 ? "過載" : "正常";
        }

        if (_info.Role == SensorRole.UpsAvr)
        {
            return v >= 1.5 ? "升壓" : v >= 0.5 ? "降壓" : "未動作";
        }

        if (_info.Role == SensorRole.UpsAcPresent)
        {
            return v >= 0.5 ? "市電" : "電池";
        }

        var format = _info.Kind switch
        {
            SensorKind.Temperature => "0.0",
            SensorKind.Fan or SensorKind.Clock or SensorKind.Control or SensorKind.Energy => "0",
            SensorKind.Power or SensorKind.Load or SensorKind.Level or SensorKind.Throughput => "0.0",
            SensorKind.Data when _info.Unit == "MB" => "0",
            SensorKind.Voltage => "0.000",
            SensorKind.Current or SensorKind.Data or SensorKind.Resistance => "0.00",
            _ => "0.##",
        };
        return v.ToString(format, Ui.Inv);
    }
}

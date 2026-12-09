using System.Management;
using System.Text;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Msi;

/// <summary>
/// MSI 筆電嵌入式控制器（EC）：CPU／GPU 風扇轉速、EC 溫度、風扇控制（實驗性）與 Shift 效能模式。
/// 透過 BIOS 的 ACPI-WMI 介面存取，不需要安裝核心驅動程式。
/// </summary>
public sealed class MsiEcProvider : IHardwareProvider
{
    private readonly ILogSink _log;
    private readonly RecoveryJournal? _journal;
    private readonly bool _allowControl;
    private MsiWmiClient? _wmi;
    private MsiEcProfile? _profile;
    private MsiFanTableController? _fanController;
    private MsiShiftModeChannel? _shiftChannel;
    private Device? _device;
    private Sensor? _cpuTemp;
    private Sensor? _gpuTemp;
    private Sensor? _cpuRpm;
    private Sensor? _gpuRpm;
    private Sensor? _cpuDuty;
    private Sensor? _gpuDuty;
    private DateTime _lastSlowPoll = DateTime.MinValue;
    private string _status = "尚未啟動";

    public MsiEcProvider(ILogSink log, RecoveryJournal? journal, bool allowControl)
    {
        _log = log;
        _journal = journal;
        _allowControl = allowControl;
    }

    public string Name => "MSI 筆電 EC";

    public string Status => _status;

    public bool IsActive => _wmi is not null && _device is not null;

    public int ExternalOverrides => _fanController?.ExternalOverrides ?? 0;

    public void Open(HardwareRegistry registry)
    {
        if (!IsMsiSystem(out var model))
        {
            _status = "非 MSI 系統";
            return;
        }

        _wmi = MsiWmiClient.TryCreate(out var reason);
        if (_wmi is null)
        {
            _status = reason;
            return;
        }

        var wmiVersion = _wmi.InvokeOutOnly("Get_WMI");
        int major = wmiVersion[1], minor = wmiVersion[2];
        var ec = _wmi.InvokeOutOnly("Get_EC");
        var firmwareText = Encoding.ASCII.GetString(ec, 2, 28).TrimEnd('\0', ' ');
        var firmware = firmwareText.Length >= 12 ? firmwareText[..12] : firmwareText;
        _profile = MsiEcProfile.ForFirmware(firmware);

        _device = registry.GetOrAdd("laptop:msi-ec", $"MSI {model}", DeviceKind.Laptop);
        _device.Detail = $"EC {firmware} · WMI {major}.{minor}";

        _cpuTemp = Add("cpu-temp", "CPU 溫度 (EC)", SensorKind.Temperature, SensorRole.CpuTemperature, 6);
        _gpuTemp = Add("gpu-temp", "獨顯溫度 (EC)", SensorKind.Temperature, SensorRole.GpuCoreTemperature, 6);
        _cpuRpm = Add("cpu-fan-rpm", "CPU 風扇", SensorKind.Fan, SensorRole.None, 10);
        _gpuRpm = Add("gpu-fan-rpm", "GPU 風扇", SensorKind.Fan, SensorRole.None, 10);
        _cpuDuty = Add("cpu-fan-duty", "CPU 風扇工作週期", SensorKind.Control, SensorRole.None, 10);
        _gpuDuty = Add("gpu-fan-duty", "GPU 風扇工作週期", SensorKind.Control, SensorRole.None, 10);

        var supportsTables = major >= 2;
        if (supportsTables)
        {
            _fanController = new MsiFanTableController(_wmi, _profile.FanTableLength, _journal, _log);
            var previous = _journal?.Previous?.Msi;
            if (previous is not null)
            {
                try
                {
                    _fanController.RestoreFrom(previous);
                    _log.Warn("上次未正常結束：已還原 MSI EC 原始風扇曲線與模式");
                }
                catch (Exception ex)
                {
                    _log.Error("還原 MSI EC 風扇設定失敗", ex);
                }
            }
        }

        var canControl = _allowControl && _profile.ControlValidated && supportsTables;
        _device.Fans.Add(new MsiEcFanChannel(_device, 0, _fanController, canControl, _cpuRpm, _cpuDuty));
        _device.Fans.Add(new MsiEcFanChannel(_device, 1, _fanController, canControl, _gpuRpm, _gpuDuty));

        var shiftValue = _wmi.ReadEc(_profile.ShiftModeAddress);
        var shiftMode = _profile.ShiftModes.FirstOrDefault(m => m.Value == shiftValue);
        if (shiftMode is not null)
        {
            var readOnlyReason = !_profile.ControlValidated
                ? "這個 EC 韌體尚未經過驗證，FanCenter 只顯示目前的模式、不會寫入 EC。"
                : !_allowControl
                    ? "目前僅監控：到「設定 › 進階」開啟「MSI 筆電 EC 風扇／效能模式控制」並重新啟動 FanCenter 後即可切換。"
                    : null;
            _shiftChannel = new MsiShiftModeChannel(_device, _wmi, _profile, _allowControl && _profile.ControlValidated, shiftMode.Key, readOnlyReason);
            _device.PowerModes.Add(_shiftChannel);
        }

        registry.MarkChanged();
        Update(DateTime.UtcNow);

        var controlText = canControl
            ? "風扇控制已啟用（實驗性）"
            : _profile.ControlValidated ? "僅監控（可於設定啟用實驗性 EC 控制）" : "僅監控（此 EC 韌體尚未驗證）";
        _status = $"{model} · EC {firmware} · {controlText}";
    }

    private Sensor Add(string key, string name, SensorKind kind, SensorRole role, int priority)
    {
        var sensor = new Sensor($"{_device!.Id}/{key}", name, kind, _device, Name)
        {
            Role = role,
            RolePriority = priority,
        };
        _device.Sensors.Add(sensor);
        return sensor;
    }

    public void Update(DateTime nowUtc)
    {
        if (_wmi is null || _profile is null || _device is null || !_device.PollingEnabled)
        {
            return;
        }

        var fans = _wmi.Call("Get_Fan", 0);
        var cpuRpm = DecodeRpm(fans, 0);
        var gpuRpm = DecodeRpm(fans, 1);
        _cpuRpm!.SetValue(cpuRpm, nowUtc);
        _gpuRpm!.SetValue(gpuRpm, nowUtc);
        _cpuTemp!.SetValue(ValidTemperature(_wmi.ReadEc(_profile.CpuTempAddress)), nowUtc);
        _gpuTemp!.SetValue(ValidTemperature(_wmi.ReadEc(_profile.GpuTempAddress)), nowUtc);
        _cpuDuty!.SetValue(DecodeDuty(_wmi.ReadEc(_profile.CpuFanDutyAddress), cpuRpm), nowUtc);
        _gpuDuty!.SetValue(DecodeDuty(_wmi.ReadEc(_profile.GpuFanDutyAddress), gpuRpm), nowUtc);

        if (nowUtc - _lastSlowPoll > TimeSpan.FromSeconds(5))
        {
            _lastSlowPoll = nowUtc;
            _shiftChannel?.Refresh();
        }

        _fanController?.Verify(nowUtc);
    }

    /// <summary>RPM = 480000 / 讀值（大端序 16 位元），讀值 0 代表停轉。</summary>
    internal static double? DecodeRpm(byte[] buffer, int fanIndex)
    {
        var raw = (buffer[1 + (fanIndex * 2)] << 8) | buffer[2 + (fanIndex * 2)];
        if (raw == 0)
        {
            return 0;
        }

        var rpm = 480000.0 / raw;
        return rpm > 12000 ? null : Math.Round(rpm);
    }

    private static double? ValidTemperature(byte value) => value is > 0 and < 125 ? value : null;

    /// <summary>高於此轉速視為風扇仍在運轉（停轉中的風扇讀值為 0）。</summary>
    internal const double SpinningRpm = 400;

    /// <summary>
    /// EC 的「即時工作週期」是該風扇曲線表依它自己的溫度查出的需求，不一定是風扇實際的輸出：
    /// 獨顯休眠時 GPU 溫度讀 0、GPU 曲線需求也是 0，共用散熱模組的 GPU 風扇卻仍跟著 CPU 運轉（本機實測約 2400 RPM）。
    /// 需求為 0 但風扇在轉時回報未知，而不是誤導的 0%。
    /// </summary>
    internal static double? DecodeDuty(byte value, double? rpm) => value switch
    {
        > 150 => null,
        0 when rpm > SpinningRpm => null,
        _ => value,
    };

    private static bool IsMsiSystem(out string model)
    {
        model = string.Empty;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            foreach (var item in searcher.Get())
            {
                using var mo = (ManagementObject)item;
                var manufacturer = mo["Manufacturer"]?.ToString() ?? string.Empty;
                model = mo["Model"]?.ToString()?.Trim() ?? string.Empty;
                if (manufacturer.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase) || manufacturer.StartsWith("MSI", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (ManagementException)
        {
        }

        return false;
    }

    public void Dispose()
    {
        try
        {
            if (_fanController?.AnyOverridden == true)
            {
                _fanController.ReleaseAll();
            }
        }
        catch (Exception ex)
        {
            _log.Error("關閉時還原 MSI EC 風扇設定失敗", ex);
        }

        _wmi?.Dispose();
        _wmi = null;
    }
}

internal sealed class MsiEcFanChannel : IFanChannel
{
    private readonly MsiFanTableController? _controller;
    private readonly int _index;

    public MsiEcFanChannel(Device device, int index, MsiFanTableController? controller, bool canControl, Sensor? rpm, Sensor? duty)
    {
        Device = device;
        _index = index;
        _controller = controller;
        CanControl = canControl && controller is not null;
        RpmSensor = rpm;
        DutySensor = duty;
    }

    public string Id => $"{Device.Id}/fan/{(_index == 0 ? "cpu" : "gpu")}";

    public string Name => _index == 0 ? "CPU 風扇" : "GPU 風扇";

    public Device Device { get; }

    public bool CanControl { get; }

    public double MinPercent => 0;

    public double MaxPercent => 100;

    public bool AllowsZero => true;

    public Sensor? RpmSensor { get; }

    public Sensor? DutySensor { get; }

    public bool IsSoftwareControlled => _controller?.IsOverridden(_index) == true;

    public double? LastCommandedPercent { get; private set; }

    public void SetPercent(double percent)
    {
        if (!CanControl)
        {
            throw new HardwareException("此風扇未啟用控制");
        }

        var value = (int)Math.Round(Math.Clamp(percent, 0, 100));
        _controller!.SetDuty(_index, value);
        LastCommandedPercent = value;
    }

    public void Release()
    {
        _controller?.Release(_index);
        LastCommandedPercent = null;
    }
}

internal sealed class MsiShiftModeChannel : IPowerModeChannel
{
    private readonly MsiWmiClient _wmi;
    private readonly MsiEcProfile _profile;

    public MsiShiftModeChannel(Device device, MsiWmiClient wmi, MsiEcProfile profile, bool canControl, string startupKey, string? readOnlyReason)
    {
        Device = device;
        _wmi = wmi;
        _profile = profile;
        CanControl = canControl;
        StartupKey = startupKey;
        CurrentKey = startupKey;
        ReadOnlyReason = readOnlyReason;
        Options = profile.ShiftModes.Select(m => new PowerModeOption(m.Key, m.Name, m.Description)).ToList();
    }

    public string Id => $"{Device.Id}/shift-mode";

    public string Name => "筆電效能模式（EC Shift）";

    public string? Description => "由 EC 調整 CPU／GPU 功耗上限，等同 MSI Center 的使用情境切換";

    public string? ReadOnlyReason { get; }

    public Device Device { get; }

    public bool CanControl { get; }

    public IReadOnlyList<PowerModeOption> Options { get; }

    public string? CurrentKey { get; private set; }

    public string? StartupKey { get; }

    public void SetMode(string key)
    {
        if (!CanControl)
        {
            throw new HardwareException("未啟用 EC 控制");
        }

        var mode = _profile.ShiftModes.FirstOrDefault(m => m.Key == key)
                   ?? throw new ArgumentException($"未知的模式：{key}", nameof(key));
        _wmi.WriteEc(_profile.ShiftModeAddress, mode.Value);
        var readBack = _wmi.ReadEc(_profile.ShiftModeAddress);
        if (readBack != mode.Value)
        {
            throw new HardwareException($"EC 效能模式寫入驗證失敗（讀回 0x{readBack:X2}）");
        }

        CurrentKey = key;
    }

    public void Refresh()
    {
        var value = _wmi.ReadEc(_profile.ShiftModeAddress);
        CurrentKey = _profile.ShiftModes.FirstOrDefault(m => m.Value == value)?.Key;
    }
}

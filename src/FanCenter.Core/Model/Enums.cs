namespace FanCenter.Core.Model;

/// <summary>感測器種類（決定單位與顯示方式）。</summary>
public enum SensorKind
{
    Temperature,
    Fan,
    Control,
    Power,
    Load,
    Clock,
    Voltage,
    Current,
    Energy,
    Data,
    Level,
    Other,

    /// <summary>傳輸速率（網路上傳／下載、儲存裝置讀寫）；預設單位 KB/s，感測器可自訂（例如 MB/s）。</summary>
    Throughput,

    /// <summary>電阻（mΩ），例如顯示卡供電線材與接頭的電阻變化。</summary>
    Resistance,
}

/// <summary>裝置種類。</summary>
public enum DeviceKind
{
    Cpu,
    Gpu,
    Motherboard,
    Laptop,
    Memory,
    Storage,
    Cooler,
    Psu,
    Other,
    Battery,
    Network,
}

/// <summary>
/// 感測器的語意角色。智慧控溫與儀表板依「角色」自動找到對應的感測器，
/// 不需要依賴各家驅動程式不同的命名方式。
/// </summary>
public enum SensorRole
{
    None = 0,
    CpuTemperature,
    CpuPower,
    CpuLoad,
    GpuCoreTemperature,
    GpuHotSpotTemperature,
    GpuMemoryTemperature,
    GpuPower,
    GpuLoad,
    GpuMemoryControllerLoad,
    GpuThrottleReasons,
    SystemTemperature,
    StorageTemperature,

    /// <summary>GPU 的 PnP 電源狀態（0＝D0 運作 … 3＝D3 休眠），讀取不會喚醒裝置。</summary>
    GpuPowerState,

    /// <summary>記憶體模組（DIMM／SODIMM）上的溫度感測器（DDR5 SPD Hub、DDR4 TSOD）。</summary>
    MemoryModuleTemperature,

    /// <summary>
    /// 顯示記憶體（專用）已用量，單位看感測器（NVML、LHM 都是 MB）。
    /// 獨立顯示卡是卡上的 VRAM；內建顯示晶片是 BIOS 從系統記憶體劃出來的固定區域（UMA）。
    /// </summary>
    GpuMemoryUsed,

    /// <summary>顯示記憶體（專用）總量。</summary>
    GpuMemoryTotal,

    /// <summary>從系統記憶體借用的共用 GPU 記憶體已用量（Windows D3D 統計，和工作管理員相同）。</summary>
    GpuSharedMemoryUsed,

    /// <summary>共用 GPU 記憶體的上限（Windows D3D 統計；NVIDIA 顯示卡 LHM 沒有提供）。</summary>
    GpuSharedMemoryTotal,
}

public static class SensorUnits
{
    public static string Of(SensorKind kind) => kind switch
    {
        SensorKind.Temperature => "°C",
        SensorKind.Fan => "RPM",
        SensorKind.Control => "%",
        SensorKind.Power => "W",
        SensorKind.Load => "%",
        SensorKind.Clock => "MHz",
        SensorKind.Voltage => "V",
        SensorKind.Current => "A",
        SensorKind.Energy => "mWh",
        SensorKind.Data => "GB",
        SensorKind.Level => "%",
        SensorKind.Throughput => "KB/s",
        SensorKind.Resistance => "mΩ",
        _ => "",
    };
}

public static class SensorRoleNames
{
    public static string Of(SensorRole role) => role switch
    {
        SensorRole.CpuTemperature => "CPU 溫度",
        SensorRole.CpuPower => "CPU 功耗",
        SensorRole.CpuLoad => "CPU 負載",
        SensorRole.GpuCoreTemperature => "GPU 核心",
        SensorRole.GpuHotSpotTemperature => "GPU 熱點",
        SensorRole.GpuMemoryTemperature => "顯示記憶體",
        SensorRole.GpuPower => "GPU 功耗",
        SensorRole.GpuLoad => "GPU 負載",
        SensorRole.GpuMemoryControllerLoad => "記憶體控制器",
        SensorRole.GpuThrottleReasons => "降頻原因",
        SensorRole.SystemTemperature => "系統溫度",
        SensorRole.StorageTemperature => "儲存裝置",
        SensorRole.GpuPowerState => "電源狀態",
        SensorRole.MemoryModuleTemperature => "記憶體模組",
        SensorRole.GpuMemoryUsed => "顯示記憶體已用",
        SensorRole.GpuMemoryTotal => "顯示記憶體總量",
        SensorRole.GpuSharedMemoryUsed => "共用記憶體已用",
        SensorRole.GpuSharedMemoryTotal => "共用記憶體上限",
        _ => "",
    };
}

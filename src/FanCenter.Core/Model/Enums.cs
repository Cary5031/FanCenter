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

    /// <summary>不斷電系統（USB 連接）。</summary>
    Ups,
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

    /// <summary>UPS 負載（額定容量的百分比），是接在 UPS 上所有設備的總和。</summary>
    UpsLoad,

    /// <summary>UPS 輸出功率（W）。</summary>
    UpsPower,

    /// <summary>UPS 輸入電壓（市電）。</summary>
    UpsInputVoltage,

    UpsOutputVoltage,

    UpsBatteryVoltage,

    UpsCharge,

    /// <summary>UPS 以目前負載估算、停電後可撐的時間（分鐘）。</summary>
    UpsRuntime,

    /// <summary>UPS 的供電來源：1＝市電，0＝電池。</summary>
    UpsAcPresent,

    /// <summary>市電低於這個電壓，UPS 就改用電池（V）。</summary>
    UpsLowTransfer,

    /// <summary>市電高於這個電壓，UPS 就改用電池（V）。</summary>
    UpsHighTransfer,

    /// <summary>UPS 過載：1＝過載。</summary>
    UpsOverload,

    /// <summary>UPS 的電壓調節：0＝未動作，1＝降壓，2＝升壓。</summary>
    UpsAvr,

    /// <summary>電源供應器的輸出功率（W）。</summary>
    PsuPower,

    /// <summary>電源供應器的負載（額定瓦數的百分比）。</summary>
    PsuLoad,

    /// <summary>電源供應器的 12 V 電壓。</summary>
    PsuVoltage,

    PsuCurrent,

    /// <summary>UPS 上除了外接電源以外的設備（主機、螢幕等）的估算用電（W）。</summary>
    UpsOtherPower,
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
        SensorRole.UpsLoad => "UPS 負載",
        SensorRole.UpsPower => "UPS 輸出功率",
        SensorRole.UpsInputVoltage => "UPS 輸入電壓",
        SensorRole.UpsOutputVoltage => "UPS 輸出電壓",
        SensorRole.UpsBatteryVoltage => "UPS 電池電壓",
        SensorRole.UpsCharge => "UPS 電量",
        SensorRole.UpsRuntime => "UPS 可撐時間",
        SensorRole.UpsAcPresent => "UPS 供電來源",
        SensorRole.UpsLowTransfer => "UPS 電壓下限",
        SensorRole.UpsHighTransfer => "UPS 電壓上限",
        SensorRole.UpsOverload => "UPS 過載",
        SensorRole.UpsAvr => "UPS 電壓調節",
        SensorRole.PsuPower => "電源輸出功率",
        SensorRole.PsuLoad => "電源負載",
        SensorRole.PsuVoltage => "電源 12V 電壓",
        SensorRole.PsuCurrent => "電源 12V 電流",
        SensorRole.UpsOtherPower => "主機與其他設備用電（估算）",
        _ => "",
    };
}

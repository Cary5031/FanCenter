using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace FanCenter.Core.Hardware.Nvidia;

/// <summary>NVIDIA Management Library (nvml.dll) 的最小 P/Invoke 宣告。</summary>
internal static class NvmlNative
{
    public const int Success = 0;
    public const int NotSupported = 3;
    public const int NoPermission = 4;
    public const int GpuIsLost = 15;

    private const string Lib = "nvml.dll";

    static NvmlNative()
    {
        // 新版驅動把 nvml.dll 放在 System32，舊版在 NVSMI 目錄
        NativeLibrary.SetDllImportResolver(typeof(NvmlNative).Assembly, Resolve);
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (!string.Equals(name, Lib, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        var candidates = new[]
        {
            Path.Combine(Environment.SystemDirectory, Lib),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", Lib),
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    public static bool IsAvailable()
    {
        try
        {
            return Resolve(Lib, typeof(NvmlNative).Assembly, null) != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PciInfo
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] BusIdLegacy;
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] BusId;

        public static PciInfo Create() => new() { BusIdLegacy = new byte[16], BusId = new byte[32] };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Utilization
    {
        public uint Gpu;
        public uint Memory;
    }

    /// <summary>nvmlMemory_t（舊版）：已用量含驅動保留的部分。單位 bytes。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryInfo
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    /// <summary>nvmlMemory_v2_t：已用量不含驅動保留的部分（與 nvidia-smi 一致）。單位 bytes。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryInfoV2
    {
        public uint Version;
        public ulong Total;
        public ulong Reserved;
        public ulong Free;
        public ulong Used;

        /// <summary>NVML_STRUCT_VERSION(Memory, 2)：結構大小 | (版本 &lt;&lt; 24)。</summary>
        public static MemoryInfoV2 Create() => new() { Version = (uint)Marshal.SizeOf<MemoryInfoV2>() | (2u << 24) };
    }

    [DllImport(Lib)] public static extern int nvmlInit_v2();
    [DllImport(Lib)] public static extern int nvmlShutdown();
    [DllImport(Lib)] public static extern IntPtr nvmlErrorString(int result);
    [DllImport(Lib)] public static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Lib)] public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Lib)] public static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
    [DllImport(Lib)] public static extern int nvmlDeviceGetUUID(IntPtr device, byte[] uuid, uint length);
    [DllImport(Lib)] public static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, ref PciInfo pci);
    [DllImport(Lib)] public static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Lib)] public static extern int nvmlDeviceGetPowerManagementLimit(IntPtr device, out uint milliwatts);
    [DllImport(Lib)] public static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint milliwatts);
    [DllImport(Lib)] public static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint min, out uint max);
    [DllImport(Lib)] public static extern int nvmlDeviceSetPowerManagementLimit(IntPtr device, uint milliwatts);
    [DllImport(Lib)] public static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temperature);
    [DllImport(Lib)] public static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization utilization);
    [DllImport(Lib)] public static extern int nvmlDeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);
    [DllImport(Lib)] public static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo memory);
    [DllImport(Lib)] public static extern int nvmlDeviceGetMemoryInfo_v2(IntPtr device, ref MemoryInfoV2 memory);

    public static string ErrorString(int result)
    {
        try
        {
            var p = nvmlErrorString(result);
            return p == IntPtr.Zero ? $"NVML 錯誤 {result}" : $"{Marshal.PtrToStringAnsi(p)} ({result})";
        }
        catch
        {
            return $"NVML 錯誤 {result}";
        }
    }

    public static string DecodeString(byte[] bytes)
    {
        var len = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, len < 0 ? bytes.Length : len).Trim();
    }
}

/// <summary>NVML 降頻原因位元（clocks event reasons）。</summary>
[Flags]
public enum GpuThrottleReason : ulong
{
    None = 0,
    GpuIdle = 0x1,
    ApplicationsClocksSetting = 0x2,
    SwPowerCap = 0x4,
    HwSlowdown = 0x8,
    SyncBoost = 0x10,
    SwThermalSlowdown = 0x20,
    HwThermalSlowdown = 0x40,
    HwPowerBrakeSlowdown = 0x80,
    DisplayClockSetting = 0x100,
}

public static class GpuThrottleReasonText
{
    public static string Describe(ulong bits)
    {
        var r = (GpuThrottleReason)bits;
        var parts = new List<string>();
        if (r.HasFlag(GpuThrottleReason.SwPowerCap))
        {
            parts.Add("功耗上限");
        }

        if (r.HasFlag(GpuThrottleReason.SwThermalSlowdown))
        {
            parts.Add("溫度降頻(軟體)");
        }

        if (r.HasFlag(GpuThrottleReason.HwThermalSlowdown))
        {
            parts.Add("溫度降頻(硬體)");
        }

        if (r.HasFlag(GpuThrottleReason.HwPowerBrakeSlowdown))
        {
            parts.Add("電源煞車");
        }

        if (r.HasFlag(GpuThrottleReason.HwSlowdown) && !r.HasFlag(GpuThrottleReason.HwThermalSlowdown) && !r.HasFlag(GpuThrottleReason.HwPowerBrakeSlowdown))
        {
            parts.Add("硬體降頻");
        }

        if (parts.Count == 0)
        {
            return r.HasFlag(GpuThrottleReason.GpuIdle) ? "閒置" : "無";
        }

        return string.Join("、", parts);
    }

    public static bool IsThermal(ulong bits) =>
        ((GpuThrottleReason)bits & (GpuThrottleReason.SwThermalSlowdown | GpuThrottleReason.HwThermalSlowdown)) != 0;
}

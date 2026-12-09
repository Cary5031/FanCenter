using System.Runtime.InteropServices;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Hardware.Lhm;
using FanCenter.Core.Hardware.Windows;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Amd;

/// <summary>
/// AMD 顯示卡驅動的感測器紀錄（atiadlxx.dll 的 ADL2_New_QueryPMLogData_Get），和 AMD Software 效能監視是同一份資料。
/// 補上 LibreHardwareMonitor 沒有對應的讀數：內顯 GFX 溫度、ASIC 功耗、NPU 使用率與時脈、VCN（影片編解碼）時脈，
/// 掛在 LHM 建立的同一個 GPU 裝置上。不碰 EC 與 SMU，不佔任何硬體互斥鎖。
/// <para>
/// 同一份紀錄裡的 CPU 溫度在內顯滿載時比 Tctl 低約 20°C（X1Pro-FanControl 2026-12-01 實測），CPU 功耗與 SmartShift
/// 也不可靠，這些都不讀。這裡的讀數預設只供顯示，不會自動加進任何控溫條件。
/// </para>
/// </summary>
public sealed class AdlPmLogProvider : IHardwareProvider
{
    private const int AdapterInfoSize = 1572;   // adl_structures.h AdapterInfo
    private const int PmLogSize = 4 + (256 * 8); // ADLPMLogDataOutput：size，接著 256 組（是否支援, 數值）
    private const int AmdVendorId = 1002;        // ADL 把 PCI 廠商代碼 0x1002 回報成十進位的 1002

    // adl_defines.h 的 ADL_PMLOG_SENSORS 編號
    private static readonly SensorSpec[] Specs =
    [
        new(28, "gfx-temp", "GPU 溫度・GFX (ADL)", SensorKind.Temperature, SensorRole.GpuCoreTemperature),
        new(23, "asic-power", "ASIC 功耗 (ADL)", SensorKind.Power, SensorRole.None),
        new(72, "npu-load", "NPU 使用率 (ADL)", SensorKind.Load, SensorRole.None),
        new(71, "npu-clock", "NPU 時脈 (ADL)", SensorKind.Clock, SensorRole.None),
        new(7, "vcn-clock", "VCN 影片編解碼時脈 (ADL)", SensorKind.Clock, SensorRole.None),
    ];

    // 驅動配置記憶體時回呼；委派要一直留著，不能被回收
    private static readonly AllocCallback Allocator = Marshal.AllocHGlobal;

    private readonly ILogSink _log;
    private readonly bool _watchDisplay;
    private readonly List<Adapter> _adapters = new();
    private IntPtr _context;
    private DisplayStateMonitor? _display;
    private string _status = "尚未啟動";

    /// <param name="watchDisplay">螢幕關閉時降低讀取頻率（讀取會喚醒深度省電中的內顯）。</param>
    public AdlPmLogProvider(ILogSink log, bool watchDisplay = true)
    {
        _log = log;
        _watchDisplay = watchDisplay;
    }

    public string Name => "AMD 顯示驅動 (ADL)";

    public string Status => _status;

    public bool IsActive => _adapters.Count > 0;

    public void Open(HardwareRegistry registry)
    {
        try
        {
            if (ADL2_Main_Control_Create(Allocator, 1, out _context) != 0 || _context == IntPtr.Zero)
            {
                _context = IntPtr.Zero;
                _status = "AMD 顯示卡驅動沒有回應";
                return;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _status = "沒有 AMD 顯示卡驅動";
            return;
        }

        try
        {
            FindAdapters(registry);
        }
        catch (EntryPointNotFoundException)
        {
            _status = "AMD 顯示卡驅動太舊（沒有感測器紀錄介面）";
        }

        if (_adapters.Count == 0)
        {
            if (_status == "尚未啟動")
            {
                _status = "找不到提供感測器紀錄的 AMD 顯示卡";
            }

            Close();
            return;
        }

        registry.MarkChanged();
        _status = string.Join("；", _adapters.Select(a => $"{a.Device.Name}：{a.Sensors.Count} 個驅動讀數（{string.Join("、", a.Sensors.Select(s => s.Sensor.Name.Replace(" (ADL)", string.Empty, StringComparison.Ordinal)))}）"));
        if (_watchDisplay)
        {
            _display = new DisplayStateMonitor();
        }
    }

    private void FindAdapters(HardwareRegistry registry)
    {
        if (ADL2_Adapter_NumberOfAdapters_Get(_context, out var count) != 0 || count <= 0)
        {
            return;
        }

        var info = Marshal.AllocHGlobal(count * AdapterInfoSize);
        try
        {
            if (ADL2_Adapter_AdapterInfo_Get(_context, info, count * AdapterInfoSize) != 0)
            {
                return;
            }

            // 同一張顯示卡會以多個轉接器（每個輸出一個）出現：依 PCI 位置去重複
            var seen = new HashSet<(int Bus, int Device, int Function)>();
            var ordinals = new Dictionary<string, int>();
            for (var i = 0; i < count; i++)
            {
                var at = i * AdapterInfoSize;
                var index = Marshal.ReadInt32(info, at + 4);
                var location = (Marshal.ReadInt32(info, at + 264), Marshal.ReadInt32(info, at + 268), Marshal.ReadInt32(info, at + 272));
                var vendor = Marshal.ReadInt32(info, at + 276);
                var name = (Marshal.PtrToStringAnsi(info + at + 280) ?? string.Empty).Trim();
                var present = Marshal.ReadInt32(info, at + 792) != 0;
                if (vendor != AmdVendorId || !present || name.Length == 0 || !seen.Add(location))
                {
                    continue;
                }

                var buffer = Marshal.AllocHGlobal(PmLogSize);
                if (ADL2_New_QueryPMLogData_Get(_context, index, buffer) != 0)
                {
                    Marshal.FreeHGlobal(buffer);
                    continue;
                }

                var ordinal = DeviceKeys.NextOrdinal(ordinals, DeviceKeys.Slug(name));
                var device = registry.GetOrAdd(DeviceKeys.Gpu(name, ordinal), name, DeviceKind.Gpu);
                device.Detail ??= "AMD";
                var adapter = new Adapter(index, device, buffer);
                foreach (var spec in Specs)
                {
                    if (Marshal.ReadInt32(buffer, 4 + (8 * spec.Index)) == 0)
                    {
                        continue;
                    }

                    var sensor = new Sensor($"{device.Id}/adl/{spec.Key}", spec.Name, spec.Kind, device, Name)
                    {
                        Role = spec.Role,
                        RolePriority = 2,
                    };
                    device.Sensors.Add(sensor);
                    adapter.Sensors.Add((spec, sensor));
                }

                if (adapter.Sensors.Count == 0)
                {
                    Marshal.FreeHGlobal(buffer);
                    continue;
                }

                _adapters.Add(adapter);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
    }

    public void Update(DateTime nowUtc)
    {
        var displayOff = _display?.IsOff == true;
        foreach (var adapter in _adapters)
        {
            if (!adapter.Device.PollingEnabled || adapter.Device.PollPaused)
            {
                continue;
            }

            var essential = adapter.Sensors.Any(p => p.Sensor.UsedByControl);
            if (!LhmProvider.IsDue(displayOff, essential, 1, 0, adapter.LastPolled, nowUtc))
            {
                continue;
            }

            adapter.LastPolled = nowUtc;
            var ok = ADL2_New_QueryPMLogData_Get(_context, adapter.Index, adapter.Buffer) == 0;
            foreach (var (spec, sensor) in adapter.Sensors)
            {
                double? value = null;
                if (ok && Marshal.ReadInt32(adapter.Buffer, 4 + (8 * spec.Index)) != 0)
                {
                    value = Sanitize(spec.Kind, Marshal.ReadInt32(adapter.Buffer, 8 + (8 * spec.Index)));
                }

                sensor.SetValue(value, nowUtc);
            }

            if (!ok && ++adapter.Failures == 5)
            {
                _log.Warn($"[{Name}] {adapter.Device.Name} 連續 {adapter.Failures} 次讀不到感測器紀錄");
            }
            else if (ok)
            {
                adapter.Failures = 0;
            }
        }
    }

    private static double? Sanitize(SensorKind kind, int value) => kind switch
    {
        SensorKind.Temperature => value is > 0 and < 150 ? value : null,
        SensorKind.Load => value is >= 0 and <= 100 ? value : null,
        SensorKind.Power => value is >= 0 and < 1000 ? value : null,
        _ => value >= 0 ? value : null,
    };

    private void Close()
    {
        foreach (var adapter in _adapters)
        {
            Marshal.FreeHGlobal(adapter.Buffer);
        }

        _adapters.Clear();
        if (_context != IntPtr.Zero)
        {
            ADL2_Main_Control_Destroy(_context);
            _context = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        _display?.Dispose();
        _display = null;
        try
        {
            Close();
        }
        catch (Exception ex)
        {
            _log.Warn($"[{Name}] 關閉時發生錯誤", ex);
        }
    }

    private sealed record SensorSpec(int Index, string Key, string Name, SensorKind Kind, SensorRole Role);

    private sealed class Adapter
    {
        public Adapter(int index, Device device, IntPtr buffer)
        {
            Index = index;
            Device = device;
            Buffer = buffer;
        }

        public int Index { get; }

        public Device Device { get; }

        public IntPtr Buffer { get; }

        public List<(SensorSpec Spec, Sensor Sensor)> Sensors { get; } = new();

        public DateTime LastPolled { get; set; } = DateTime.MinValue;

        public int Failures { get; set; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AllocCallback(int size);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Main_Control_Create(AllocCallback callback, int connectedOnly, out IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Main_Control_Destroy(IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int count);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr context, IntPtr info, int size);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, IntPtr data);
}

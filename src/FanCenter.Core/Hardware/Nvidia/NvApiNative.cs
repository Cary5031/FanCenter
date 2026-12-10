using System.Runtime.InteropServices;

namespace FanCenter.Core.Hardware.Nvidia;

/// <summary>
/// NVIDIA NVAPI（驅動內建 nvapi64.dll）的最小介面：初始化、列舉實體 GPU、PCI 匯流排編號，
/// 以及兩個未公開的電源政策查詢（讀各供電輸入的功耗與電流，見 <see cref="GpuPowerRails"/>）。
/// NVAPI 只匯出 <c>nvapi_QueryInterface</c>，其他函式都用 ID 取得；找不到 DLL 或函式時視為不可用，不丟例外。
/// 只讀，不呼叫任何設定函式。
/// </summary>
internal static unsafe class NvApiNative
{
    public const int Ok = 0;

    private const uint InitializeId = 0x0150E828;
    private const uint EnumPhysicalGpusId = 0xE5AC921F;
    private const uint GetBusIdId = 0x1BE0B8E5;

    // 未公開：LibreHardwareMonitor PR #2594 反組譯驅動得到的 ID
    private const uint ClientOcInfoGetStatusId = 0x67F31384;
    private const uint ClientOcMeasurementGetStatusId = 0x31B7A4CD;

    private const int MaxPhysicalGpus = 64;

    private static readonly object Sync = new();
    private static bool _loaded;
    private static bool _available;
    private static delegate* unmanaged[Cdecl]<uint, IntPtr> _queryInterface;
    private static delegate* unmanaged[Cdecl]<IntPtr, byte*, int> _ocInfo;
    private static delegate* unmanaged[Cdecl]<IntPtr, byte*, int> _ocMeasurement;

    /// <summary>載入並初始化 NVAPI；兩個電源政策查詢都存在才回傳 true。可重複呼叫。</summary>
    public static bool TryInitialize()
    {
        lock (Sync)
        {
            if (_loaded)
            {
                return _available;
            }

            _loaded = true;
            if (!NativeLibrary.TryLoad("nvapi64.dll", out var lib) || !NativeLibrary.TryGetExport(lib, "nvapi_QueryInterface", out var query))
            {
                return false;
            }

            _queryInterface = (delegate* unmanaged[Cdecl]<uint, IntPtr>)query;
            var initialize = (delegate* unmanaged[Cdecl]<int>)_queryInterface(InitializeId);
            _ocInfo = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int>)_queryInterface(ClientOcInfoGetStatusId);
            _ocMeasurement = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int>)_queryInterface(ClientOcMeasurementGetStatusId);
            _available = initialize != null && _ocInfo != null && _ocMeasurement != null
                         && _queryInterface(EnumPhysicalGpusId) != IntPtr.Zero && _queryInterface(GetBusIdId) != IntPtr.Zero
                         && initialize() == Ok;
            return _available;
        }
    }

    /// <summary>列舉實體 GPU 與它們的 PCI 匯流排編號。列舉與讀匯流排編號不會喚醒休眠中的 GPU。</summary>
    public static IReadOnlyList<(IntPtr Handle, uint Bus)> EnumerateGpus()
    {
        var result = new List<(IntPtr, uint)>();
        if (!TryInitialize())
        {
            return result;
        }

        var enumerate = (delegate* unmanaged[Cdecl]<IntPtr*, int*, int>)_queryInterface(EnumPhysicalGpusId);
        var getBusId = (delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)_queryInterface(GetBusIdId);
        var handles = stackalloc IntPtr[MaxPhysicalGpus];
        var count = 0;
        if (enumerate(handles, &count) != Ok)
        {
            return result;
        }

        for (var i = 0; i < Math.Min(count, MaxPhysicalGpus); i++)
        {
            uint bus;
            if (getBusId(handles[i], &bus) == Ok)
            {
                result.Add((handles[i], bus));
            }
        }

        return result;
    }

    /// <summary>電源政策的項目定義（<c>NvAPI_GPU_ClientOcInfoGetStatus</c>）；緩衝區開頭要先寫好版本與項目遮罩。</summary>
    public static int OcInfo(IntPtr gpu, byte[] buffer)
    {
        fixed (byte* p = buffer)
        {
            return _ocInfo(gpu, p);
        }
    }

    /// <summary>電源政策的即時量測（<c>NvAPI_GPU_ClientOcMeasurementGetStatus</c>）；緩衝區開頭要先寫好版本與項目遮罩。</summary>
    public static int OcMeasurement(IntPtr gpu, byte[] buffer)
    {
        fixed (byte* p = buffer)
        {
            return _ocMeasurement(gpu, p);
        }
    }
}

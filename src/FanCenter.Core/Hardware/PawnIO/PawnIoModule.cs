using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using FanCenter.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace FanCenter.Core.Hardware.PawnIO;

/// <summary>
/// 載入到 PawnIO 驅動的一個模組（ACPI EC、Ryzen SMU…）。模組二進位檔取自 LibreHardwareMonitorLib 的內嵌資源
/// （PawnIO 官方簽章的模組），呼叫則自己做：LHM 的包裝在驅動不在或呼叫失敗時會靜默回傳 0，
/// 這裡每個呼叫都檢查結果、失敗就丟例外，控制程式不會把「讀不到」當成 0 °C、0 W 或 0%。
/// 一個實例對應一個驅動控制代碼（關閉即卸載模組），只在控制執行緒使用。
/// </summary>
internal sealed class PawnIoModule : IDisposable
{
    private const uint DeviceType = 41394u << 16;
    private const uint IoctlExecute = DeviceType | (0x841 << 2);
    private const uint IoctlLoadBinary = DeviceType | (0x821 << 2);
    private const int FunctionNameLength = 32;
    private const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;

    private readonly SafeFileHandle _handle;

    private PawnIoModule(SafeFileHandle handle, string name)
    {
        _handle = handle;
        Name = name;
    }

    public string Name { get; }

    /// <summary>載入 LHM 內嵌的模組（例如「LpcACPIEC」、「RyzenSMU」）。驅動未安裝／未啟動或載入失敗時丟出例外。</summary>
    public static PawnIoModule Load(string moduleName)
    {
        var resource = $"LibreHardwareMonitor.Resources.PawnIo.{moduleName}.bin";
        byte[] binary;
        using (var stream = typeof(LibreHardwareMonitor.Hardware.Computer).Assembly.GetManifestResourceStream(resource))
        {
            if (stream is null)
            {
                throw new HardwareException($"LibreHardwareMonitorLib 裡找不到 PawnIO 模組 {moduleName}");
            }

            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            binary = memory.ToArray();
        }

        var handle = CreateFile(DevicePath, GenericRead | GenericWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new HardwareException($"無法開啟 PawnIO 驅動（{Describe(error)}）：請確認已安裝 PawnIO 並以系統管理員身分執行");
        }

        if (!DeviceIoControl(handle, IoctlLoadBinary, binary, binary.Length, null, 0, out _, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new HardwareException($"PawnIO 拒絕載入模組 {moduleName}（{Describe(error)}）");
        }

        return new PawnIoModule(handle, moduleName);
    }

    /// <summary>呼叫模組函式；回傳 <paramref name="outputLength"/> 個 64 位元值。</summary>
    public long[] Execute(string function, ReadOnlySpan<long> input, int outputLength)
    {
        if (_handle.IsClosed)
        {
            throw new ObjectDisposedException($"PawnIO {Name}");
        }

        var inBytes = new byte[FunctionNameLength + (input.Length * sizeof(long))];
        Encoding.ASCII.GetBytes(function, 0, Math.Min(function.Length, FunctionNameLength - 1), inBytes, 0);
        MemoryMarshal.AsBytes(input).CopyTo(inBytes.AsSpan(FunctionNameLength));
        var outBytes = new byte[outputLength * sizeof(long)];
        if (!DeviceIoControl(_handle, IoctlExecute, inBytes, inBytes.Length, outBytes, outBytes.Length, out var returned, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            throw new HardwareException($"PawnIO {Name}.{function} 失敗（{Describe(error)}）");
        }

        if (returned < outBytes.Length)
        {
            throw new HardwareException($"PawnIO {Name}.{function} 只回傳 {returned} 位元組（預期 {outBytes.Length}）");
        }

        var result = new long[outputLength];
        Buffer.BlockCopy(outBytes, 0, result, 0, outBytes.Length);
        return result;
    }

    public void Dispose() => _handle.Dispose();

    private static string Describe(int error) => $"{new Win32Exception(error).Message}，錯誤碼 {error}";

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);
}

/// <summary>
/// 跨行程的具名互斥鎖（LibreHardwareMonitor、HWiNFO、UXTU 等工具共用同名的鎖協調 EC／PCI 存取）。
/// Mutex 有執行緒親和性：取得與釋放必須在同一執行緒（控制執行緒）。
/// </summary>
internal sealed class GlobalLock : IDisposable
{
    private readonly Mutex _mutex;

    public GlobalLock(string name)
    {
        Name = name;
        try
        {
            _mutex = new Mutex(false, name);
        }
        catch (UnauthorizedAccessException)
        {
            // 別的程式（例如以服務身分執行的監控工具）建立了權限較嚴的同名鎖：只要求等待／釋放權限開啟
            _mutex = Mutex.OpenExisting(name);
        }
    }

    public string Name { get; }

    /// <summary>取得鎖；逾時丟出 <see cref="HardwareException"/>。</summary>
    public Releaser Acquire(int timeoutMilliseconds)
    {
        try
        {
            if (!_mutex.WaitOne(timeoutMilliseconds))
            {
                throw new HardwareException($"其他程式正在使用硬體（等待 {Name} 逾時）");
            }
        }
        catch (AbandonedMutexException)
        {
            // 前一個持有者異常結束：鎖已轉給我們
        }

        return new Releaser(_mutex);
    }

    public void Dispose() => _mutex.Dispose();

    public readonly struct Releaser : IDisposable
    {
        private readonly Mutex _mutex;

        public Releaser(Mutex mutex)
        {
            _mutex = mutex;
        }

        public void Dispose() => _mutex.ReleaseMutex();
    }
}

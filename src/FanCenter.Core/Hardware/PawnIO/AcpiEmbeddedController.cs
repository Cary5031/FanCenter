using System.Diagnostics;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.PawnIO;

/// <summary>嵌入式控制器（EC）記憶體的讀寫介面。整批操作只取得一次 EC 互斥鎖；只在控制執行緒使用。</summary>
internal interface IEmbeddedController : IDisposable
{
    /// <summary>依序讀取多個位置。任何一個失敗就丟出例外（不會回傳假的 0）。</summary>
    byte[] Read(IReadOnlyList<byte> registers);

    /// <summary>依序寫入多個位置（不讀回；呼叫端自己讀回確認）。</summary>
    void Write(IReadOnlyList<(byte Register, byte Value)> writes);
}

/// <summary>I/O 埠存取。實際經 PawnIO；測試時以模擬的 EC 取代。</summary>
internal interface IPortIo : IDisposable
{
    byte In(byte port);

    void Out(byte port, byte value);
}

/// <summary>經 PawnIO 的 LpcACPIEC 模組存取 I/O 埠。</summary>
internal sealed class PawnIoPorts : IPortIo
{
    private readonly PawnIoModule _module;
    private readonly long[] _portArgument = new long[1];
    private readonly long[] _writeArguments = new long[2];

    public PawnIoPorts(PawnIoModule module)
    {
        _module = module;
    }

    public byte In(byte port)
    {
        _portArgument[0] = port;
        return (byte)_module.Execute("ioctl_pio_read", _portArgument, 1)[0];
    }

    public void Out(byte port, byte value)
    {
        _writeArguments[0] = port;
        _writeArguments[1] = value;
        _module.Execute("ioctl_pio_write", _writeArguments, 0);
    }

    public void Dispose() => _module.Dispose();
}

/// <summary>
/// 標準 ACPI EC 介面（資料埠 0x62、指令／狀態埠 0x66），經 PawnIO 的 LpcACPIEC 模組存取 I/O 埠。
/// <para>
/// 與 LibreHardwareMonitor 的 <c>WindowsEmbeddedControllerIO</c> 不同：
/// 不做 0xFF 的記憶體分頁切換（那會在每次讀取時寫 EC 0xFF）、等待逾時就丟例外而不是略過等待或回傳 0，
/// 開始交易前若輸出緩衝區還有別人的資料，先等它被取走，不會把作業系統 ACPI 驅動的回應搶來當自己的。
/// </para>
/// <para>
/// 與 LHM、HWiNFO 等工具共用 <c>Global\Access_EC</c> 互斥鎖。Windows 自己的 ACPI EC 驅動不使用這個鎖，
/// 偶爾會和這裡的交易交錯（實測約每幾百次讀取一次：回應被它取走，或 EC 一時忙碌），所以單一位置的交易逾時就整個重來，
/// 最多 <see cref="Attempts"/> 次；寫入後一律由呼叫端讀回確認。
/// </para>
/// </summary>
internal sealed class AcpiEmbeddedController : IEmbeddedController
{
    /// <summary>單一位置的讀取或寫入最多試幾次。</summary>
    public const int Attempts = 3;

    private const byte DataPort = 0x62;
    private const byte CommandPort = 0x66;
    private const byte OutputFull = 0x01;
    private const byte InputFull = 0x02;
    private const byte ReadCommand = 0x80;
    private const byte WriteCommand = 0x81;
    private const int LockTimeoutMilliseconds = 500;
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromMilliseconds(30);

    private readonly IPortIo _ports;
    private readonly GlobalLock _lock;

    internal AcpiEmbeddedController(IPortIo ports, GlobalLock ecLock)
    {
        _ports = ports;
        _lock = ecLock;
    }

    /// <summary>開始交易前發現並丟棄的殘留輸出位元組數（診斷用）。</summary>
    public int StaleBytesDrained { get; private set; }

    /// <summary>交易逾時後重來的次數（診斷用）。</summary>
    public int Retries { get; private set; }

    public static AcpiEmbeddedController Open()
    {
        var module = PawnIoModule.Load("LpcACPIEC");
        try
        {
            return new AcpiEmbeddedController(new PawnIoPorts(module), new GlobalLock(@"Global\Access_EC"));
        }
        catch
        {
            module.Dispose();
            throw;
        }
    }

    public byte[] Read(IReadOnlyList<byte> registers)
    {
        var values = new byte[registers.Count];
        using (_lock.Acquire(LockTimeoutMilliseconds))
        {
            for (var i = 0; i < registers.Count; i++)
            {
                values[i] = ReadByte(registers[i]);
            }
        }

        return values;
    }

    public void Write(IReadOnlyList<(byte Register, byte Value)> writes)
    {
        using (_lock.Acquire(LockTimeoutMilliseconds))
        {
            foreach (var (register, value) in writes)
            {
                WriteByte(register, value);
            }
        }
    }

    public void Dispose()
    {
        _ports.Dispose();
        _lock.Dispose();
    }

    private byte ReadByte(byte register)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                BeginTransaction();
                _ports.Out(CommandPort, ReadCommand);
                WaitInputEmpty("讀取指令");
                _ports.Out(DataPort, register);
                if (!WaitFor(OutputFull, set: true))
                {
                    throw new HardwareException($"EC 沒有回應讀取 0x{register:X2}（逾時）");
                }

                return _ports.In(DataPort);
            }
            catch (HardwareException ex)
            {
                // 重讀同一個位置：晚到的舊回應若在下次開始前出現會被丟棄；就算在重讀時才到，也是同一個位置的值
                Retry(ex, attempt);
            }
        }
    }

    private void WriteByte(byte register, byte value)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                BeginTransaction();
                _ports.Out(CommandPort, WriteCommand);
                WaitInputEmpty("寫入指令");
                _ports.Out(DataPort, register);
                WaitInputEmpty($"寫入位置 0x{register:X2}");
                _ports.Out(DataPort, value);
                WaitInputEmpty($"寫入 0x{register:X2} 的值");
                return;
            }
            catch (HardwareException ex)
            {
                // 寫入指令會讓 EC 放棄做到一半的交易，所以整筆重寫是安全的（同一個位置寫同一個值）
                Retry(ex, attempt);
            }
        }
    }

    private void Retry(HardwareException ex, int attempt)
    {
        if (attempt >= Attempts)
        {
            throw new HardwareException($"{ex.Message}，重試 {Attempts} 次仍失敗", ex);
        }

        Retries++;
    }

    private void BeginTransaction()
    {
        WaitInputEmpty("開始交易");
        if ((Status() & OutputFull) == 0)
        {
            return;
        }

        // 輸出緩衝區還有資料：可能是作業系統的 ACPI EC 驅動正在進行的交易（它不使用 Global\Access_EC），
        // 先給它時間取走。仍在代表是沒人要的殘留資料（例如之前逾時的讀取晚到的回應），讀掉丟棄再開始，
        // 否則下一個讀取會拿到這個舊位元組。
        if (!WaitFor(OutputFull, set: false))
        {
            _ports.In(DataPort);
            StaleBytesDrained++;
        }
    }

    private void WaitInputEmpty(string step)
    {
        if (!WaitFor(InputFull, set: false))
        {
            throw new HardwareException($"EC 忙碌中（{step}時輸入緩衝區一直是滿的）");
        }
    }

    private bool WaitFor(byte flag, bool set)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (((Status() & flag) != 0) == set)
            {
                return true;
            }

            if (Stopwatch.GetElapsedTime(started) > WaitTimeout)
            {
                return false;
            }

            Thread.SpinWait(32);
        }
    }

    private byte Status() => _ports.In(CommandPort);
}

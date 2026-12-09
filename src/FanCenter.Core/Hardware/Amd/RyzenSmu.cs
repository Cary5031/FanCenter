using System.Diagnostics;
using FanCenter.Core.Hardware.PawnIO;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Amd;

/// <summary>Ryzen SMU 的存取：PM table 讀取與 MP1 信箱指令。只在控制執行緒使用；測試時以假的實作取代。</summary>
internal interface IRyzenSmu : IDisposable
{
    /// <summary>LibreHardwareMonitor 的 CpuCodeName 編號（Strix Point＝31）。</summary>
    int CodeName { get; }

    /// <summary>找出 PM table（之後才能讀取），回傳 PM table 版本。</summary>
    uint ResolvePmTable();

    /// <summary>請 SMU 更新 PM table 後讀取開頭 <paramref name="count"/> 個浮點數。</summary>
    float[] ReadPmTable(int count);

    /// <summary>對 MP1 信箱送一個指令（一個參數），回傳 SMU 的回應碼（1＝成功；0＝SMU 忙碌、沒有送出）。</summary>
    uint SendMp1(uint command, uint argument);
}

/// <summary>
/// 經 PawnIO 的 RyzenSMU 模組存取 SMU（和 UXTU、RyzenAdj、X1Pro-FanControl 相同的信箱位址與指令）。
/// 與 LibreHardwareMonitor、UXTU、HWiNFO 共用 <c>Global\Access_PCI</c> 互斥鎖；
/// 不借用 LHM 的 RyzenSmu 類別：它用 LHM 內部的鎖，<c>Computer.Close()</c> 後就失效（X1Pro-FanControl 踩過）。
/// </summary>
internal sealed class PawnIoRyzenSmu : IRyzenSmu
{
    // Strix Point 的 MP1 信箱（RyzenAdj lib/nb_smu_ops.c、UXTU RyzenSmu.cs）
    private const uint Mp1Message = 0x3B10928;
    private const uint Mp1Response = 0x3B10978;
    private const uint Mp1Argument = 0x3B10998;
    private const int LockTimeoutMilliseconds = 500;
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromMilliseconds(200);

    private readonly PawnIoModule _module;
    private readonly GlobalLock _lock;
    private readonly long[] _one = new long[1];
    private readonly long[] _two = new long[2];

    private PawnIoRyzenSmu(PawnIoModule module, GlobalLock pciLock)
    {
        _module = module;
        _lock = pciLock;
        CodeName = (int)_module.Execute("ioctl_get_code_name", [], 1)[0];
    }

    public int CodeName { get; }

    public static PawnIoRyzenSmu Open()
    {
        var module = PawnIoModule.Load("RyzenSMU");
        GlobalLock? pciLock = null;
        try
        {
            pciLock = new GlobalLock(@"Global\Access_PCI");
            return new PawnIoRyzenSmu(module, pciLock);
        }
        catch
        {
            pciLock?.Dispose();
            module.Dispose();
            throw;
        }
    }

    public uint ResolvePmTable()
    {
        using (_lock.Acquire(LockTimeoutMilliseconds))
        {
            return (uint)_module.Execute("ioctl_resolve_pm_table", [], 2)[0];
        }
    }

    public float[] ReadPmTable(int count)
    {
        long[] raw;
        using (_lock.Acquire(LockTimeoutMilliseconds))
        {
            _module.Execute("ioctl_update_pm_table", [], 0);
            raw = _module.Execute("ioctl_read_pm_table", [], (count + 1) / 2);
        }

        var values = new float[count];
        Buffer.BlockCopy(raw, 0, values, 0, count * sizeof(float));
        return values;
    }

    public uint SendMp1(uint command, uint argument)
    {
        using (_lock.Acquire(LockTimeoutMilliseconds))
        {
            // 回應是 0 代表 SMU 還在處理上一個指令（別的工具送的）：不插隊
            if (WaitResponse() == 0)
            {
                return 0;
            }

            WriteRegister(Mp1Response, 0);
            WriteRegister(Mp1Argument, argument);
            for (var i = 1u; i < 6; i++)
            {
                WriteRegister(Mp1Argument + (4 * i), 0);
            }

            WriteRegister(Mp1Message, command);
            return WaitResponse();
        }
    }

    private uint WaitResponse()
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var value = ReadRegister(Mp1Response);
            if (value != 0)
            {
                return value;
            }

            if (Stopwatch.GetElapsedTime(started) > ResponseTimeout)
            {
                return 0;
            }

            Thread.SpinWait(64);
        }
    }

    private uint ReadRegister(uint register)
    {
        _one[0] = register;
        return (uint)(_module.Execute("ioctl_read_smu_register", _one, 1)[0] & 0xFFFFFFFF);
    }

    private void WriteRegister(uint register, uint value)
    {
        _two[0] = register;
        _two[1] = value;
        _module.Execute("ioctl_write_smu_register", _two, 0);
    }

    public void Dispose()
    {
        _module.Dispose();
        _lock.Dispose();
    }
}

/// <summary>CPU 的三個功耗上限（W）：STAPM（長時間平均）、PPT Fast（瞬間）、PPT Slow（短時間平均）。</summary>
internal readonly record struct SmuLimits(double Stapm, double Fast, double Slow)
{
    public double Max => Math.Max(Stapm, Math.Max(Fast, Slow));

    public double this[int index] => index switch
    {
        0 => Stapm,
        1 => Fast,
        _ => Slow,
    };

    public static SmuLimits Uniform(double watts) => new(watts, watts, watts);

    public static SmuLimits? From(double[]? values) =>
        values is { Length: 3 } v && v.All(x => double.IsFinite(x) && x is >= 1 and <= 300) ? new SmuLimits(v[0], v[1], v[2]) : null;

    public double[] ToArray() => [Stapm, Fast, Slow];

    public bool Matches(SmuLimits other, double tolerance = 0.5) =>
        Math.Abs(Stapm - other.Stapm) <= tolerance && Math.Abs(Fast - other.Fast) <= tolerance && Math.Abs(Slow - other.Slow) <= tolerance;

    /// <summary>
    /// 一個設定值對應的三個上限。<paramref name="watts"/> 不高於 <paramref name="baseline"/> 的最大值時，
    /// 每個上限取 min(原值, 設定值)：只會往下壓，原本就比較低的維持不變；等於最大值就是原值。
    /// 高於原本的最大值時三個都設成設定值（與 UXTU、X1Pro-FanControl 相同）。每個上限都隨設定值單調遞增。
    /// </summary>
    public static SmuLimits Map(double watts, SmuLimits baseline)
    {
        var max = baseline.Max;
        if (Math.Abs(watts - max) < 0.5)
        {
            return baseline;
        }

        return watts > max
            ? Uniform(watts)
            : new SmuLimits(Math.Min(baseline.Stapm, watts), Math.Min(baseline.Fast, watts), Math.Min(baseline.Slow, watts));
    }

    public override string ToString()
    {
        var values = ToArray().Select(v => Math.Round(v, 1)).ToArray();
        return values.Distinct().Count() == 1 ? $"{values[0]:0.#} W" : $"{values[0]:0.#}/{values[1]:0.#}/{values[2]:0.#} W";
    }
}

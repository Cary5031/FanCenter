using System.Diagnostics;
using FanCenter.Core.Hardware.PawnIO;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>
/// ACPI EC 的埠協定（資料埠 0x62、指令／狀態埠 0x66）。模擬 Windows 的 ACPI EC 驅動和 FanCenter 交錯時的情況：
/// 回應被它取走、殘留沒人要的舊回應、EC 一時忙碌（實機上約每幾百次讀取發生一次）。
/// </summary>
public sealed class EcProtocolTests
{
    private static AcpiEmbeddedController Open(SimulatedEcPorts ports) =>
        new(ports, new GlobalLock($@"Local\FanCenter-EcTest-{Guid.NewGuid():N}"));

    [Fact]
    public void ReadsAndWritesThroughThePortProtocol()
    {
        var ports = new SimulatedEcPorts();
        ports.Memory[0x09] = 53;
        using var ec = Open(ports);

        Assert.Equal(new byte[] { 53, 0 }, ec.Read([0x09, 0x30]));
        ec.Write([(0x30, 60), (0x33, 60)]);
        Assert.Equal(60, ports.Memory[0x30]);
        Assert.Equal(60, ports.Memory[0x33]);
        Assert.Equal(0, ec.Retries);
    }

    [Fact]
    public void ResponseTakenByAnotherDriverIsReadAgain()
    {
        var ports = new SimulatedEcPorts { StealResponses = 1 };
        ports.Memory[0x1C] = 32;
        using var ec = Open(ports);

        Assert.Equal(new byte[] { 32 }, ec.Read([0x1C]));
        Assert.Equal(1, ec.Retries);
    }

    [Fact]
    public void LeftoverResponseIsDiscardedInsteadOfReturned()
    {
        var ports = new SimulatedEcPorts();
        ports.Memory[0x09] = 53;
        ports.LeaveStaleOutput(0xAA); // 之前逾時的讀取晚到的回應，沒有人取走
        using var ec = Open(ports);

        Assert.Equal(new byte[] { 53 }, ec.Read([0x09]));
        Assert.Equal(1, ec.StaleBytesDrained);
    }

    [Fact]
    public void BusyEcIsRetriedForWrites()
    {
        var ports = new SimulatedEcPorts();
        ports.BusyFor(TimeSpan.FromMilliseconds(45)); // 比單次等待（30 ms）久、比兩次短：第二次就等到了
        using var ec = Open(ports);

        ec.Write([(0x30, 60)]);
        Assert.Equal(60, ports.Memory[0x30]);
        Assert.Equal(1, ec.Retries);
    }

    [Fact]
    public void PersistentTimeoutGivesUpAfterAllAttempts()
    {
        var ports = new SimulatedEcPorts { StealResponses = AcpiEmbeddedController.Attempts };
        using var ec = Open(ports);

        var ex = Assert.Throws<HardwareException>(() => ec.Read([0x09]));
        Assert.Contains("逾時", ex.Message);
        Assert.Contains($"重試 {AcpiEmbeddedController.Attempts} 次", ex.Message);
    }
}

/// <summary>模擬的 ACPI EC：狀態位元 OBF＝0x01、IBF＝0x02，指令 0x80 讀、0x81 寫。</summary>
internal sealed class SimulatedEcPorts : IPortIo
{
    private Phase _phase;
    private byte _address;
    private byte? _output;
    private long _busyUntil;

    private enum Phase
    {
        Idle,
        ReadAddress,
        WriteAddress,
        WriteValue,
    }

    public byte[] Memory { get; } = new byte[256];

    /// <summary>接下來幾次讀取的回應被「作業系統的驅動」取走：輸出緩衝區一直沒有資料。</summary>
    public int StealResponses { get; set; }

    public void LeaveStaleOutput(byte value) => _output = value;

    public void BusyFor(TimeSpan duration) =>
        _busyUntil = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);

    public byte In(byte port)
    {
        if (port == 0x66)
        {
            var status = _output is null ? 0 : 0x01;
            if (Stopwatch.GetTimestamp() < _busyUntil)
            {
                status |= 0x02;
            }

            return (byte)status;
        }

        var value = _output ?? 0;
        _output = null;
        return value;
    }

    public void Out(byte port, byte value)
    {
        if (port == 0x66)
        {
            _phase = value switch
            {
                0x80 => Phase.ReadAddress,
                0x81 => Phase.WriteAddress,
                _ => Phase.Idle,
            };
            return;
        }

        switch (_phase)
        {
            case Phase.ReadAddress:
                _phase = Phase.Idle;
                if (StealResponses > 0)
                {
                    StealResponses--;
                }
                else
                {
                    _output = Memory[value];
                }

                break;
            case Phase.WriteAddress:
                _address = value;
                _phase = Phase.WriteValue;
                break;
            case Phase.WriteValue:
                Memory[_address] = value;
                _phase = Phase.Idle;
                break;
        }
    }

    public void Dispose()
    {
    }
}

using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Msi;

/// <summary>可序列化的 EC 原始狀態（用於當機後還原）。</summary>
public sealed class MsiRecoveryState
{
    public byte ApFlags { get; set; }

    public byte[] CpuTable { get; set; } = Array.Empty<byte>();

    public byte[] GpuTable { get; set; } = Array.Empty<byte>();

    public DateTime CapturedUtc { get; set; }
}

/// <summary>
/// 以 EC 內建「進階風扇曲線」達成任意轉速：把 7 段曲線全部寫成同一個百分比，
/// 再把 Get_AP/Set_AP 子功能 1 的旗標 bit7 設起來（Advanced 模式＝依曲線表運轉）。
/// 交還控制時寫回原始曲線與旗標。
/// </summary>
internal sealed class MsiFanTableController
{
    private const byte ApSubFanMode = 1;
    private const byte AdvancedBit = 0x80;

    private readonly MsiWmiClient _wmi;
    private readonly int _tableLength;
    private readonly RecoveryJournal? _journal;
    private readonly ILogSink _log;
    private readonly bool[] _overridden = new bool[2];
    private readonly int[] _lastWritten = { -1, -1 };
    private MsiRecoveryState? _original;
    private DateTime _lastVerify = DateTime.MinValue;

    public MsiFanTableController(MsiWmiClient wmi, int tableLength, RecoveryJournal? journal, ILogSink log)
    {
        _wmi = wmi;
        _tableLength = tableLength;
        _journal = journal;
        _log = log;
    }

    public int ExternalOverrides { get; private set; }

    public bool AnyOverridden => _overridden[0] || _overridden[1];

    public bool IsOverridden(int fan) => _overridden[fan];

    public void SetDuty(int fan, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        Capture();
        if (!_overridden[fan] || _lastWritten[fan] != percent)
        {
            WriteFlat(fan, (byte)percent);
            _overridden[fan] = true;
            _lastWritten[fan] = percent;
        }

        EnsureAdvanced();
    }

    public void Release(int fan)
    {
        if (!_overridden[fan])
        {
            return;
        }

        if (_original is not null)
        {
            WriteTable(fan, fan == 0 ? _original.CpuTable : _original.GpuTable);
        }

        _overridden[fan] = false;
        _lastWritten[fan] = -1;
        if (!AnyOverridden)
        {
            RestoreFlags();
        }
    }

    /// <summary>定期確認設定沒有被其他程式（例如 MSI Center）改掉。</summary>
    public void Verify(DateTime nowUtc)
    {
        if (!AnyOverridden || nowUtc - _lastVerify < TimeSpan.FromSeconds(10))
        {
            return;
        }

        _lastVerify = nowUtc;
        var external = EnsureAdvanced();
        for (var fan = 0; fan < 2; fan++)
        {
            if (!_overridden[fan])
            {
                continue;
            }

            var table = ReadTable(fan);
            if (table.Any(b => b != _lastWritten[fan]))
            {
                WriteFlat(fan, (byte)_lastWritten[fan]);
                external = true;
            }
        }

        if (external)
        {
            ExternalOverrides++;
            _log.Warn("偵測到其他程式（例如 MSI Center）修改了 EC 風扇設定，已重新套用");
        }
    }

    /// <summary>上次異常結束時留下的狀態：寫回原始曲線與旗標。</summary>
    public void RestoreFrom(MsiRecoveryState state)
    {
        if (state.CpuTable.Length == _tableLength)
        {
            WriteTable(0, state.CpuTable);
        }

        if (state.GpuTable.Length == _tableLength)
        {
            WriteTable(1, state.GpuTable);
        }

        var ap = _wmi.Call("Get_AP", ApSubFanMode);
        ap[0] = ApSubFanMode;
        ap[1] = state.ApFlags;
        _wmi.Invoke("Set_AP", ap);
    }

    public void ReleaseAll()
    {
        Release(0);
        Release(1);
    }

    private void Capture()
    {
        if (_original is not null)
        {
            return;
        }

        var ap = _wmi.Call("Get_AP", ApSubFanMode);
        _original = new MsiRecoveryState
        {
            ApFlags = ap[1],
            CpuTable = ReadTable(0),
            GpuTable = ReadTable(1),
            CapturedUtc = DateTime.UtcNow,
        };
        var snapshot = _original;
        _journal?.Update(s => s.Msi = snapshot);
        _log.Info($"已備份 EC 風扇設定：模式 0x{snapshot.ApFlags:X2}，CPU [{string.Join(",", snapshot.CpuTable)}]，GPU [{string.Join(",", snapshot.GpuTable)}]");
    }

    private byte[] ReadTable(int fan)
    {
        var buffer = _wmi.Call("Get_Fan", (byte)(fan + 1));
        return buffer.AsSpan(2, _tableLength).ToArray();
    }

    private void WriteFlat(int fan, byte percent)
    {
        var table = new byte[_tableLength];
        Array.Fill(table, percent);
        WriteTable(fan, table);
    }

    private void WriteTable(int fan, byte[] table)
    {
        var sub = (byte)(fan + 1);
        var buffer = _wmi.Call("Get_Fan", sub);
        buffer[0] = sub;
        table.AsSpan(0, Math.Min(table.Length, _tableLength)).CopyTo(buffer.AsSpan(2));
        _wmi.Invoke("Set_Fan", buffer);

        var check = ReadTable(fan);
        if (!check.AsSpan().SequenceEqual(table.AsSpan(0, _tableLength)))
        {
            throw new HardwareException("EC 風扇曲線寫入後驗證失敗");
        }
    }

    /// <returns>是否必須重新開啟 Advanced 模式（在 <see cref="Verify"/> 中代表被外部改掉）。</returns>
    private bool EnsureAdvanced()
    {
        var ap = _wmi.Call("Get_AP", ApSubFanMode);
        if ((ap[1] & AdvancedBit) != 0)
        {
            return false;
        }

        ap[0] = ApSubFanMode;
        ap[1] = (byte)((ap[1] & 0x0F) | AdvancedBit); // 清掉 Silent/Basic 位元，只保留 Advanced
        _wmi.Invoke("Set_AP", ap);
        return true;
    }

    private void RestoreFlags()
    {
        if (_original is null)
        {
            return;
        }

        var ap = _wmi.Call("Get_AP", ApSubFanMode);
        ap[0] = ApSubFanMode;
        ap[1] = _original.ApFlags;
        _wmi.Invoke("Set_AP", ap);
        _original = null;
        _journal?.Update(s => s.Msi = null);
        _log.Info("已還原 EC 風扇模式與原始曲線");
    }
}

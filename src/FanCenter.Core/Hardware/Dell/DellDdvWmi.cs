using System.Management;
using System.Runtime.InteropServices;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Dell;

/// <summary>
/// Dell BIOS 的 DDV（Dell Data Vault）ACPI-WMI 介面。FanCenter 只用兩個查詢方法，不寫入任何東西。
/// 測試時以假物件取代。
/// </summary>
internal interface IDellDdv : IDisposable
{
    /// <summary>介面版本（ReturnVersion）。</summary>
    uint ReadVersion();

    /// <summary>風扇感測器資料（FanSensorInformation）：WMI 已拆成宣告長度與資料兩個輸出參數。</summary>
    (uint RawSize, byte[] RawData) ReadFanSensors();
}

/// <summary>
/// root\WMI:DDVWmiMethodFunction（GUID 8A42EA14-4F2A-FD45-6422-0087F7A7E608）。
/// 每個方法的輸入是 32 位元的 arg2（電池相關方法用來指定電池，風扇與溫度方法固定為 0）。
/// Dell 沒有公開文件；格式取自 Linux 核心的 dell-wmi-ddv 驅動，DDV 出錯時可能回傳不完整的資料，呼叫端要檢查格式。
/// </summary>
internal sealed class DellDdvWmi : IDellDdv
{
    private const string MissingReason = "沒有 Dell DDV WMI 介面（非 Dell 系統或 BIOS 不支援）";

    private readonly object _gate = new();
    private readonly ManagementObject _ddv;

    private DellDdvWmi(ManagementObject ddv)
    {
        _ddv = ddv;
    }

    public static DellDdvWmi? TryCreate(out string reason)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\WMI");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM DDVWmiMethodFunction"));
            ManagementObject? active = null;
            foreach (var item in searcher.Get())
            {
                var mo = (ManagementObject)item;
                if (active is null && mo["Active"] is bool isActive && isActive)
                {
                    active = mo;
                }
                else
                {
                    mo.Dispose();
                }
            }

            if (active is null)
            {
                reason = MissingReason;
                return null;
            }

            reason = string.Empty;
            return new DellDdvWmi(active);
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.InvalidClass)
        {
            reason = MissingReason;
        }
        catch (ManagementException ex)
        {
            reason = $"Dell DDV WMI 介面不可用（{ex.ErrorCode}）";
        }
        catch (UnauthorizedAccessException)
        {
            reason = "存取 Dell DDV WMI 介面需要系統管理員權限";
        }
        catch (COMException ex)
        {
            reason = $"Dell DDV WMI 介面不可用（0x{ex.HResult:X8}）";
        }

        return null;
    }

    public uint ReadVersion()
    {
        using var outParams = Invoke("ReturnVersion");
        return outParams["argr"] is uint version
            ? version
            : throw new HardwareException("Dell DDV ReturnVersion 回傳格式錯誤");
    }

    public (uint RawSize, byte[] RawData) ReadFanSensors()
    {
        using var outParams = Invoke("FanSensorInformation");
        if (outParams["RawSize"] is not uint size)
        {
            throw new HardwareException("Dell DDV FanSensorInformation 回傳格式錯誤");
        }

        return (size, outParams["RawData"] as byte[] ?? Array.Empty<byte>());
    }

    private ManagementBaseObject Invoke(string method)
    {
        // 韌體的 ACPI 方法不保證執行緒安全：所有呼叫序列化
        lock (_gate)
        {
            using var inParams = _ddv.GetMethodParameters(method);
            inParams["arg2"] = 0u;
            return _ddv.InvokeMethod(method, inParams, null)
                   ?? throw new HardwareException($"Dell DDV {method} 沒有回傳資料");
        }
    }

    public void Dispose() => _ddv.Dispose();
}

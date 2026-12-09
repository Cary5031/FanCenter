using System.Globalization;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.Amd;
using FanCenter.Core.Hardware.PawnIO;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Minisforum;

/// <summary>
/// AI X1 Pro 的唯讀診斷傾印（命令列 <c>x1pro-dump</c>）：EC 溫度、兩張風扇轉速表與簽章、Ryzen SMU 的功耗上限、
/// X1Pro-FanControl 是否在執行。只讀，不寫 EC、不送 SMU 指令。
/// </summary>
public static class X1ProDiagnostics
{
    public static void Dump(TextWriter output)
    {
        var (board, bios) = MinisforumEcProvider.ReadBoard();
        output.WriteLine($"主機板：{(board.Length == 0 ? "(讀不到)" : board)} · BIOS {(bios.Length == 0 ? "(讀不到)" : bios)}"
                         + (string.Equals(board, X1ProEc.Board, StringComparison.OrdinalIgnoreCase) ? "（AI X1 Pro）" : $"（不是 AI X1 Pro 的 {X1ProEc.Board}）"));
        output.WriteLine($"X1Pro-FanControl：{PeerText()}");
        output.WriteLine();

        DumpEc(output);
        output.WriteLine();
        DumpSmu(output);
    }

    /// <summary>
    /// 協調鎖 <c>Global\X1Pro-FanControl</c> 不只 X1Pro-FanControl 會持有：FanCenter 改寫 EC 風扇或 CPU 功耗上限期間也持有它，
    /// 所以 FanCenter 在執行時要說明兩種可能。
    /// </summary>
    private static string PeerText()
    {
        if (!new X1ProFanControlPeer().IsRunning())
        {
            return "沒有執行";
        }

        return MutexExists(InstanceLock.HardwareControlName)
            ? "協調鎖存在：FanCenter 正在控制 EC 風扇或 CPU 功耗上限（也可能是 X1Pro-FanControl 在執行）"
            : "執行中（FanCenter 只會監看 EC 風扇與 CPU 功耗上限）";
    }

    private static bool MutexExists(string name)
    {
        try
        {
            if (Mutex.TryOpenExisting(name, out var existing))
            {
                existing.Dispose();
                return true;
            }

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void DumpEc(TextWriter output)
    {
        output.WriteLine("── 嵌入式控制器（ACPI EC，經 PawnIO）──");
        AcpiEmbeddedController ec;
        try
        {
            ec = AcpiEmbeddedController.Open();
        }
        catch (Exception ex) when (ex is HardwareException or UnauthorizedAccessException or IOException)
        {
            output.WriteLine($"  無法開啟 EC：{ex.Message}");
            return;
        }

        using (ec)
        {
            var temps = ec.Read([X1ProEc.Unknown04, X1ProEc.SystemTemperature, X1ProEc.Unknown06, X1ProEc.CpuTemperature]);
            output.WriteLine($"  0x09 CPU 溫度        {temps[3],4} °C");
            output.WriteLine($"  0x05 主機板熱敏電阻  {temps[1],4} °C");
            output.WriteLine($"  0x04（用途未確認）   {temps[0],4}");
            output.WriteLine($"  0x06（用途未確認）   {temps[2],4}");

            foreach (var table in new[] { X1ProEc.Main, X1ProEc.Aux })
            {
                var duties = ec.Read(table.DutyRegisters);
                var signature = ec.Read(table.SignatureRegisters);
                var selector = ec.Read([table.SelectorRegister])[0];
                var segment = table.Segment(selector);
                output.WriteLine();
                output.WriteLine($"  {table.Name}轉速表：{EcFanTable.Format(duties)}"
                                 + (table.IsDefault(duties) ? "（BIOS 預設）" : $"（BIOS 預設是 {EcFanTable.Format(table.DefaultDuties)}）"));
                output.WriteLine($"    位置：{string.Join(" ", table.DutyRegisters.Select(r => $"0x{r:X2}"))}");
                output.WriteLine($"    簽章：[{string.Join(",", signature)}] {(table.MatchesSignature(signature) ? "✓ 與已知配置相符，可以控制" : $"✗ 和已知配置 [{string.Join(",", table.Signature)}] 不同，FanCenter 不會寫入")}");
                output.WriteLine($"    選段溫度 0x{table.SelectorRegister:X2} = {selector} °C → 第 {segment + 1} 段（{duties[segment]}%）"
                                 + (table.SelectorVerified ? string.Empty : "（選段來源未驗證，僅供參考）"));
            }
        }
    }

    private static void DumpSmu(TextWriter output)
    {
        output.WriteLine("── Ryzen SMU（經 PawnIO）──");
        PawnIoRyzenSmu smu;
        try
        {
            smu = PawnIoRyzenSmu.Open();
        }
        catch (Exception ex) when (ex is HardwareException or UnauthorizedAccessException or IOException)
        {
            output.WriteLine($"  無法開啟 SMU：{ex.Message}");
            return;
        }

        using (smu)
        {
            output.WriteLine($"  CPU 代號編號：{smu.CodeName}{(smu.CodeName == RyzenSmuProvider.StrixPointCodeName ? "（Strix Point）" : "（不是 Strix Point，FanCenter 不會調整）")}");
            var version = smu.ResolvePmTable();
            var known = RyzenSmuProvider.KnownPmTables.Contains(version);
            output.WriteLine($"  PM table 版本：0x{version:X6}{(known ? string.Empty : "（未驗證的版本，FanCenter 不讀也不寫）")}");
            if (!known)
            {
                return;
            }

            var table = smu.ReadPmTable(6);
            string W(float v) => v.ToString("0.0", CultureInfo.InvariantCulture).PadLeft(6);
            output.WriteLine($"  STAPM  上限 {W(table[0])} W   目前 {W(table[1])} W（長時間平均）");
            output.WriteLine($"  Fast   上限 {W(table[2])} W   目前 {W(table[3])} W（瞬間）");
            output.WriteLine($"  Slow   上限 {W(table[4])} W   目前 {W(table[5])} W（短時間平均）");
            if (!RyzenSmuProvider.IsPlausible(table))
            {
                output.WriteLine("  ⚠ 讀到的值不合理（PM table 剛更新時偶爾發生），請再執行一次");
            }
        }
    }
}

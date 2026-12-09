using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace FanCenter.App.Infrastructure;

/// <summary>
/// 內附的 PawnIO 驅動安裝程式。LibreHardwareMonitor 需要 PawnIO 才能讀取 CPU 核心溫度、主機板 Super I/O 等低階資料；
/// FanCenter 把官方簽章的安裝程式（未修改）嵌在執行檔裡，偵測到未安裝時經使用者同意後靜默安裝，不需另外下載。
/// <para>
/// 安全：安裝程式解到新的暫存資料夾後，以「禁止其他程式寫入／刪除」的方式開著檔案，
/// 比對 SHA-256 與內建值相符才執行，確保執行的就是官方檔案（驗證與執行之間無法被替換）。
/// </para>
/// </summary>
public static class PawnIoSetup
{
    public const string BundledVersion = "2.2.0";

    private const string ResourceName = "PawnIO_setup.exe";

    /// <summary>官方 PawnIO_setup.exe 2.2.0 的 SHA-256（與 winget 套件 namazso.PawnIO 相同）。</summary>
    private const string BundledSha256 = "1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032";

    /// <summary>Windows 的 ERROR_SUCCESS_REBOOT_REQUIRED：已安裝，重新開機後生效。</summary>
    private const int RebootRequired = 3010;

    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(2);

    /// <summary>PawnIO 驅動服務是否已註冊。</summary>
    public static bool IsInstalled
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            return key is not null;
        }
    }

    /// <summary>已安裝的版本（取自「程式和功能」），未安裝或查不到時為 null。</summary>
    public static string? InstalledVersion
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            return key?.GetValue("DisplayVersion") as string;
        }
    }

    public static bool IsBundled => typeof(PawnIoSetup).Assembly.GetManifestResourceInfo(ResourceName) is not null;

    /// <summary>給介面顯示的狀態文字。</summary>
    public static string StatusText =>
        IsInstalled
            ? $"已安裝{(InstalledVersion is { } v ? $" {v}" : string.Empty)}：可讀取 CPU 核心溫度與主機板風扇"
            : "未安裝：讀不到 CPU 核心溫度與主機板（Super I/O）風扇";

    public sealed record Result(bool Ok, bool RebootRequired, string Message);

    /// <summary>
    /// 解出內附的安裝程式、驗證後以靜默模式安裝（呼叫端需已具系統管理員權限）。會阻塞直到安裝結束，請勿在 UI 執行緒長時間呼叫。
    /// </summary>
    public static Result Install()
    {
        var directory = Path.Combine(Path.GetTempPath(), "FanCenter-PawnIO-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Extract(directory);

            // 開著檔案直到安裝結束：允許讀取／執行，禁止其他程式寫入或刪除
            using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexString(SHA256.HashData(locked));
            if (!string.Equals(hash, BundledSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new Result(false, false, $"內附的 PawnIO 安裝程式驗證失敗（SHA-256 {hash}），未安裝");
            }

            using var process = Process.Start(new ProcessStartInfo(path, "-install -silent")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = directory,
            }) ?? throw new InvalidOperationException("無法啟動 PawnIO 安裝程式");

            if (!process.WaitForExit(InstallTimeout))
            {
                return new Result(false, false, $"PawnIO 安裝程式超過 {InstallTimeout.TotalMinutes:0} 分鐘沒有結束");
            }

            return process.ExitCode switch
            {
                0 when IsInstalled => new Result(true, false, $"已安裝 PawnIO 驅動 {BundledVersion}（FanCenter 內附）"),
                RebootRequired => new Result(true, true, $"已安裝 PawnIO 驅動 {BundledVersion}，重新開機後生效"),
                0 => new Result(false, false, "PawnIO 安裝程式已結束，但系統中找不到 PawnIO 服務"),
                var code => new Result(false, false, $"PawnIO 安裝失敗（錯誤碼 {code}）"),
            };
        }
        catch (Exception ex)
        {
            return new Result(false, false, $"PawnIO 安裝失敗：{ex.Message}");
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception)
            {
                // 暫存資料夾刪不掉不影響結果
            }
        }
    }

    /// <summary>把內附的安裝程式寫到新建的資料夾，回傳檔案路徑。</summary>
    internal static string Extract(string directory)
    {
        using var resource = typeof(PawnIoSetup).Assembly.GetManifestResourceStream(ResourceName)
                             ?? throw new FileNotFoundException("執行檔中沒有內附 PawnIO 安裝程式");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ResourceName);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            resource.CopyTo(file);
        }

        return path;
    }
}

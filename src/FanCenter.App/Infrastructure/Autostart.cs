using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace FanCenter.App.Infrastructure;

/// <summary>
/// 登入時自動啟動。本程式需要系統管理員權限，放在「啟動」資料夾或 Run 機碼每次都會跳出 UAC，
/// 所以改用工作排程器的「以最高權限執行」工作；並關閉「僅在接上電源時啟動」與「執行超過 3 天停止」
/// 這兩個預設值（筆電用電池時也要控溫、程式要一直執行）。
/// </summary>
public static class Autostart
{
    private const string TaskName = "FanCenter";

    public static bool IsEnabled()
    {
        var (code, _) = Run($"/Query /TN \"{TaskName}\"");
        return code == 0;
    }

    public static (bool Ok, string Message) Enable()
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "FanCenter.exe");
        var user = WindowsIdentity.GetCurrent().Name;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>FanCenter 智慧散熱中樞：登入時在背景啟動。</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <Delay>PT5S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <Arguments>--minimized</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
        var path = Path.Combine(Path.GetTempPath(), $"fancenter-task-{Environment.ProcessId}.xml");
        try
        {
            File.WriteAllText(path, xml, Encoding.Unicode);
            var (code, output) = Run($"/Create /TN \"{TaskName}\" /XML \"{path}\" /F");
            return code == 0 ? (true, "已建立登入時自動啟動的排程工作") : (false, output.Trim());
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    public static (bool Ok, string Message) Disable()
    {
        var (code, output) = Run($"/Delete /TN \"{TaskName}\" /F");
        return code == 0 ? (true, "已移除自動啟動") : (false, output.Trim());
    }

    private static (int Code, string Output) Run(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("schtasks.exe", arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                process.Kill();
                return (-1, "schtasks 逾時");
            }

            return (process.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

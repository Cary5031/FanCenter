#Requires -RunAsAdministrator
<#
.SYNOPSIS
  把 FanCenter 狀態網頁（FanCenter.Web）安裝成 Windows 服務，或移除它。

.DESCRIPTION
  1. 複製發行檔到安裝資料夾（預設 C:\Program Files\FanCenter\Web）。
  2. 建立資料夾 %ProgramData%\FanCenter\Web（存取金鑰、歷史資料），關閉繼承：
     只有 SYSTEM、Administrators、這個服務（NT SERVICE\FanCenterWeb）與安裝的使用者（唯讀）能讀。
  3. 註冊事件記錄來源 FanCenterWeb，建立服務 FanCenterWeb：
     以 NT AUTHORITY\LocalService（低權限）執行、延遲自動啟動、當掉自動重新啟動。
  4. 啟動服務並檢查 http://127.0.0.1:<Port>/healthz。

  服務只綁定 127.0.0.1，要從外部連線請用 Cloudflare Tunnel 等反向代理轉到這個連接埠。
  FanCenter 本身要在設定頁開啟「提供本機狀態 API」，網頁才有資料。
  再次執行就是更新：保留存取金鑰與歷史資料。

.EXAMPLE
  dotnet publish src\FanCenter.Web -c Release -o publish\web
  pwsh -File tools\install-web.ps1

.EXAMPLE
  # 從 GitHub Release 的 FanCenter.Web-<版本>.zip 解壓縮後，在那個資料夾裡執行（程式檔就在腳本旁邊）
  powershell -ExecutionPolicy Bypass -File .\install-web.ps1

.EXAMPLE
  pwsh -File tools\install-web.ps1 -Uninstall            # 移除服務與程式，保留金鑰與歷史資料
  pwsh -File tools\install-web.ps1 -Uninstall -RemoveData
#>
[CmdletBinding()]
param(
    # dotnet publish 的輸出資料夾；預設：腳本旁邊有程式檔（Release 的 zip）就用腳本所在的資料夾，否則用 ..\publish\web
    [string]$Source,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'FanCenter\Web'),
    [ValidateRange(1024, 65535)]
    [int]$Port = 8766,
    # 可以讀存取金鑰的使用者（不用以系統管理員身分也能讀），預設是執行這個腳本的使用者
    [string]$ReaderSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value,
    [switch]$Uninstall,
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'FanCenterWeb'
$ExeName = 'FanCenter.Web.exe'

# Windows PowerShell 5.1 以 -File 執行時，參數預設值裡的 $PSScriptRoot 是空的，所以在這裡決定
$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $Source) {
    $Source = if (Test-Path (Join-Path $scriptDir $ExeName)) { $scriptDir } else { Join-Path $scriptDir '..\publish\web' }
}
$DataDir = Join-Path $env:ProgramData 'FanCenter\Web'

# 依 Windows 命令列規則加上引號（含引號的參數，例如 binPath）
function ConvertTo-CommandLineArg([string]$Value) {
    if ($Value -eq '') { return '""' }
    if ($Value -notmatch '[\s"]') { return $Value }
    $escaped = [regex]::Replace($Value, '(\\*)"', { param($m) ($m.Groups[1].Value * 2) + '\"' })
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

# 命令列自己組好再交給 sc.exe：Windows PowerShell 5.1 傳給原生程式時不會跳脫參數裡的引號，binPath 會被拆壞
function Invoke-Sc([string[]]$Arguments) {
    $psi = New-Object Diagnostics.ProcessStartInfo 'sc.exe', ((($Arguments | ForEach-Object { ConvertTo-CommandLineArg $_ })) -join ' ')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $p = [Diagnostics.Process]::Start($psi)
    $output = $p.StandardOutput.ReadToEnd() + $p.StandardError.ReadToEnd()
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) {
        throw "sc.exe $($Arguments[0]) 失敗（$($p.ExitCode)）：$output"
    }
}

function Stop-WebService {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Stopped') {
        Write-Host "停止服務 $ServiceName…"
        Stop-Service -Name $ServiceName -Force
        $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
}

# 只清掉看起來是本程式的安裝資料夾，避免參數打錯時刪到別的東西
function Clear-InstallDir {
    if (-not (Test-Path $InstallDir)) { return }
    $items = @(Get-ChildItem -LiteralPath $InstallDir -Force)
    if ($items.Count -eq 0) { return }
    if (-not (Test-Path (Join-Path $InstallDir $ExeName))) {
        throw "$InstallDir 不是空的，也沒有 $ExeName，不清除。請確認 -InstallDir。"
    }
    $items | Remove-Item -Recurse -Force
}

if ($Uninstall) {
    Stop-WebService
    if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
        Invoke-Sc @('delete', $ServiceName)
        Write-Host "已移除服務 $ServiceName"
    }
    Clear-InstallDir
    if (Test-Path $InstallDir) { Remove-Item -LiteralPath $InstallDir -Force }
    if ([Diagnostics.EventLog]::SourceExists($ServiceName)) {
        [Diagnostics.EventLog]::DeleteEventSource($ServiceName)
    }
    if ($RemoveData -and (Test-Path $DataDir)) {
        Remove-Item -LiteralPath $DataDir -Recurse -Force
        Write-Host "已刪除 $DataDir（存取金鑰與歷史資料）"
    } elseif (Test-Path $DataDir) {
        Write-Host "保留 $DataDir（存取金鑰與歷史資料）；要一起刪除請加 -RemoveData"
    }
    return
}

$resolved = Resolve-Path $Source -ErrorAction SilentlyContinue
if ($resolved) { $Source = $resolved.Path }
if ($resolved -and [IO.Path]::GetFullPath($Source).TrimEnd('\') -ieq [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')) {
    throw "-Source 和安裝資料夾相同（$InstallDir），請從發行檔或解壓縮的資料夾安裝"
}
if (-not $resolved -or -not (Test-Path (Join-Path $Source $ExeName))) {
    throw "找不到發行檔。請先執行：dotnet publish src\FanCenter.Web -c Release -o publish\web（或用 -Source 指定）"
}
if (-not (Test-Path (Join-Path $Source 'wwwroot\index.html'))) {
    throw "$Source 缺少 wwwroot，請用 dotnet publish 的輸出（不是 bin 資料夾）"
}

# 更新到一半失敗時，把原本的服務啟動回來（程式檔可能已經換成新版）
$wasInstalled = [bool](Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)
trap {
    if ($wasInstalled -and (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status -eq 'Stopped') {
        Write-Host "安裝失敗，重新啟動原本的服務 $ServiceName" -ForegroundColor Yellow
        Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    }
    break
}

# 1. 程式檔
Stop-WebService
Clear-InstallDir
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path $Source '*') -Destination $InstallDir -Recurse -Force
Write-Host "已複製程式到 $InstallDir"

# 2. 服務（先建立，NT SERVICE\FanCenterWeb 這個身分才存在）
$exe = Join-Path $InstallDir $ExeName
$binPath = "`"$exe`" --Web:Port=$Port"
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Invoke-Sc @('config', $ServiceName, 'binPath=', $binPath, 'start=', 'delayed-auto')
} else {
    Invoke-Sc @('create', $ServiceName, 'binPath=', $binPath, 'obj=', 'NT AUTHORITY\LocalService', 'start=', 'delayed-auto', 'DisplayName=', 'FanCenter 狀態網頁')
}
Invoke-Sc @('description', $ServiceName, '唯讀的 FanCenter 狀態網頁（需要登入），只綁定 127.0.0.1。')
Invoke-Sc @('sidtype', $ServiceName, 'unrestricted')
Invoke-Sc @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/30000/restart/60000')

# 3. 資料夾權限：關閉繼承（ProgramData 預設讓所有使用者可讀）
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
$grants = @(
    '*S-1-5-18:(OI)(CI)F',          # SYSTEM
    '*S-1-5-32-544:(OI)(CI)F',      # Administrators
    "NT SERVICE\$($ServiceName):(OI)(CI)M"
)
if ($ReaderSid) { $grants += "*$($ReaderSid):(OI)(CI)RX" }
$icaclsArgs = @($DataDir, '/inheritance:r', '/grant:r') + $grants
$output = & icacls.exe @icaclsArgs 2>&1
if ($LASTEXITCODE -ne 0) { throw "icacls 失敗：$output" }
Write-Host "已設定 $DataDir 的權限"

# 4. 事件記錄來源（LocalService 不能自己建立）
if (-not [Diagnostics.EventLog]::SourceExists($ServiceName)) {
    [Diagnostics.EventLog]::CreateEventSource($ServiceName, 'Application')
}

# 5. 啟動並檢查
Start-Service -Name $ServiceName
$health = $null
for ($i = 0; $i -lt 20 -and -not $health; $i++) {
    Start-Sleep -Milliseconds 500
    try { $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/healthz" -TimeoutSec 3 } catch { }
}
if (-not $health) {
    throw "服務已啟動，但 http://127.0.0.1:$Port/healthz 沒有回應。請看事件檢視器 → Windows 記錄 → 應用程式（來源 $ServiceName）。"
}

$keyPath = Join-Path $DataDir 'access-key.txt'
Write-Host ''
Write-Host "完成：http://127.0.0.1:$Port/（FanCenter 狀態：$($health.fanCenter)）"
Write-Host "存取金鑰在 $keyPath"
Write-Host "複製到剪貼簿：Get-Content '$keyPath' | Set-Clipboard"
if ($health.fanCenter -eq 'unreachable') {
    Write-Host '讀不到 FanCenter：請在 FanCenter 設定頁開啟「提供本機狀態 API」。' -ForegroundColor Yellow
}

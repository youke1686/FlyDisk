<#
.SYNOPSIS
  FlyDisk 启动冒烟测试：启动真实 FlyDisk.exe，确认不闪退、不产生新的 crash.log、能出现窗口，然后正常关闭。

.DESCRIPTION
  这是仓库内的最小启动回归脚本，专门防住「发布包/开发构建双击后启动即崩」这类问题
  （例如 2026-12-17 修掉的异常模式注册顺序错误：基线会在部分机器上于启动阶段抛出
  InvalidOperationException，进程静默退出且没有任何 crash.log）。

  安全边界：
  * 脚本只启动程序并等待窗口出现，**不会**点击「启动加速」，不会让任何盘脱机；
  * 已强制要求管理员（FlyDisk.exe manifest = requireAdministrator）；
  * 若本机已有 FlyDisk.exe 在运行则直接中止，避免单实例互斥体让新进程立即退出被误判成崩溃；
  * 正常情况下通过关闭主窗口退出；若窗口不响应，才强制结束本次启动的进程（启动阶段尚未接管磁盘）。

  完整的真机 I/O 冒烟（打开加速 → 4K 顺序/随机读写 → 停止 → 联机后回读校验）使用同目录的
  smoke_stress.py（交互式，需人工点击加速/停止并重新联机目标盘）。

.EXAMPLE
  # 在「以管理员身份运行」的 PowerShell 中：
  .\smoke_startup.ps1

.EXAMPLE
  # 指定 exe（例如发布包）与超时：
  .\smoke_startup.ps1 -Exe D:\机械增压\_build\UI\FlyDisk.exe -StartupTimeoutSec 20

.EXAMPLE
  # 非管理员也可先验证路径/参数（不启动进程）：
  .\smoke_startup.ps1 -DryRun

.NOTES
  退出码：0 通过；非 0 = 脚本抛错（找不到 exe、已有实例、非管理员、进程退出、crash.log 增长、无窗口）。
#>
[CmdletBinding()]
param(
    [string]$Exe,
    [ValidateRange(3, 120)]
    [int]$StartupTimeoutSec = 20,
    [ValidateRange(1, 60)]
    [int]$CloseTimeoutSec = 10,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

function Test-IsAdministrator {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

$repoRoot = $PSScriptRoot

if (-not $Exe) {
    $candidates = @(
        (Join-Path $repoRoot '..\_build\UI\FlyDisk.exe'),
        (Join-Path $repoRoot 'publish\FlyDisk.exe'),
        (Join-Path $repoRoot 'FlyDisk\bin\Debug\net10.0-windows\win-x64\FlyDisk.exe'),
        (Join-Path $repoRoot 'FlyDisk\bin\Release\net10.0-windows\win-x64\publish\FlyDisk.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $Exe = (Resolve-Path -LiteralPath $candidate).Path
            break
        }
    }
}

if (-not $Exe -or -not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
    throw "找不到 FlyDisk.exe。请先构建（例如 dotnet build FlyDisk\FlyDisk\FlyDisk.csproj -c Debug -o ..\_build\UI），或用 -Exe 参数指定路径。"
}

$Exe = (Resolve-Path -LiteralPath $Exe).Path
$dataDir = Join-Path $env:ProgramData 'FlyDisk'
$crashLog = Join-Path $dataDir 'crash.log'
$debugLog = Join-Path $dataDir 'debug-security.log'

Write-Host ("FlyDisk 启动冒烟：{0}" -f $Exe)

if ($DryRun) {
    $isAdminNow = Test-IsAdministrator
    Write-Host ("DryRun：管理员={0}" -f $isAdminNow)
    Write-Host ("  crash.log        = {0}" -f $crashLog)
    Write-Host ("  debug-security.log = {0}" -f $debugLog)
    exit 0
}

if (-not (Test-IsAdministrator)) {
    throw "启动冒烟需要管理员权限（FlyDisk.exe 的 manifest 为 requireAdministrator）。请在「以管理员身份运行」的 PowerShell 中执行本脚本。"
}

$existing = @(Get-Process -Name 'FlyDisk' -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    $pids = ($existing | ForEach-Object { $_.Id }) -join ', '
    throw "已有 FlyDisk.exe 在运行（PID $pids）。请先正常停止加速并退出程序，避免单实例互斥把本次启动当成第二实例直接退出。"
}

$crashBefore = 0
if (Test-Path -LiteralPath $crashLog) {
    $crashBefore = (Get-Item -LiteralPath $crashLog).Length
}

function Get-CrashLogLength {
    if (Test-Path -LiteralPath $crashLog) {
        return (Get-Item -LiteralPath $crashLog).Length
    }
    return 0
}

$proc = $null

try {
    $proc = Start-Process -FilePath $Exe -WorkingDirectory (Split-Path -LiteralPath $Exe -Parent) -PassThru
    Write-Host ("已启动 PID {0}，等待窗口（最多 {1} 秒）…" -f $proc.Id, $StartupTimeoutSec)

    $deadline = (Get-Date).AddSeconds($StartupTimeoutSec)
    $sawWindow = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
        $proc.Refresh()

        if ($proc.HasExited) {
            throw ("进程在启动后退出（退出码 {0}），疑似启动即崩。请查看 {1} 与 Windows 事件查看器（.NET Runtime 1026 / Application Error）。" -f $proc.ExitCode, $debugLog)
        }

        $crashNow = Get-CrashLogLength
        if ($crashNow -gt $crashBefore) {
            throw ("启动期间写入了 crash.log（{0} -> {1} 字节），启动失败。请查看 {2}。" -f $crashBefore, $crashNow, $crashLog)
        }

        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) {
            $sawWindow = $true
            break
        }
    }

    if (-not $sawWindow) {
        throw ("{0} 秒内没有等到窗口（进程仍在运行但 MainWindowHandle=0），启动可能卡住。请查看 {1}。" -f $StartupTimeoutSec, $debugLog)
    }

    # 窗口出现后再观察一秒，避免「刚出窗口就崩」被误判为通过。
    Start-Sleep -Seconds 1
    $proc.Refresh()
    if ($proc.HasExited) {
        throw ("窗口出现后进程随即退出（退出码 {0}），疑似启动后期崩溃。请查看 {1}。" -f $proc.ExitCode, $debugLog)
    }
    $crashNow = Get-CrashLogLength
    if ($crashNow -gt $crashBefore) {
        throw ("窗口出现后写入了 crash.log（{0} -> {1} 字节），启动失败。请查看 {2}。" -f $crashBefore, $crashNow, $crashLog)
    }

    Write-Host ("通过：窗口已出现（PID {0}），未新增 crash.log。" -f $proc.Id)
}
finally {
    if ($null -ne $proc) {
        try {
            $proc.Refresh()
            if (-not $proc.HasExited) {
                Write-Host "关闭 FlyDisk.exe…"
                [void]$proc.CloseMainWindow()
                if (-not $proc.WaitForExit($CloseTimeoutSec * 1000)) {
                    Write-Warning ("{0} 秒内未正常退出，强制结束 PID {1}（脚本未触发启动加速，仅关闭启动窗口）。" -f $CloseTimeoutSec, $proc.Id)
                    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
                    try { [void]$proc.WaitForExit(5000) } catch { }
                }
            }
        }
        catch {
            Write-Warning ("关闭 FlyDisk.exe 时出错：{0}" -f $_.Exception.Message)
        }
    }
}

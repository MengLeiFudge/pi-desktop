param(
    [Parameter(Mandatory)][int]$CallerPid,
    [Parameter(Mandatory)][long]$Started,
    [Parameter(Mandatory)][string]$Destination
)

$ErrorActionPreference = 'Stop'
$handoff = Join-Path $env:LOCALAPPDATA 'PiDesk\rebuild'
$stem = Join-Path $handoff "$CallerPid-$Started"
$program = Join-Path $Destination 'PiDesk.exe'
$staged = Join-Path $PSScriptRoot 'PiDesk'
$previous = Join-Path $PSScriptRoot 'previous'
$mutex = [Threading.Mutex]::new($false, 'Local\PiDesk.Rebuild')
$locked = $closed = $moved = $installed = $false
$failure = $null

function Start-Panel {
    $info = [Diagnostics.ProcessStartInfo]::new($program)
    $info.WorkingDirectory = $Destination
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    if (Test-Path -LiteralPath "$stem.json" -PathType Leaf) {
        $info.Arguments = '--restore-rebuild "' + $stem + '.json"'
    }
    $panel = [Diagnostics.Process]::Start($info)
    try {
        if ($panel.WaitForExit(4000)) { throw "面板启动后提前退出（$($panel.ExitCode)）。" }
    } finally { $panel.Dispose() }
}

try {
    $old = Get-Process -Id $CallerPid
    if ($old.Path -ne $program -or $old.StartTime.ToUniversalTime().Ticks -ne $Started) {
        throw '发起更新的 PiDesk 面板已改变。'
    }
    New-Item -ItemType Directory -Path $handoff -Force | Out-Null
    [IO.File]::Delete("$stem.error")
    try { $locked = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw '已有其他更新或编译任务正在运行。' }
    if (!(Test-Path -LiteralPath (Join-Path $staged 'PiDesk.exe') -PathType Leaf)) { throw '更新目录不完整。' }
    [IO.File]::WriteAllText("$stem.request", '')
    if (!$old.CloseMainWindow() -or !$old.WaitForExit(15000)) { throw '旧面板未能正常关闭，已取消更新。' }
    $closed = $true
    [IO.Directory]::Move($Destination, $previous)
    $moved = $true
    [IO.Directory]::Move($staged, $Destination)
    $installed = $true
    Start-Panel
} catch {
    $failure = $_.Exception.Message
    if ($closed) {
        try {
            if ($installed) { [IO.Directory]::Move($Destination, $staged) }
            if ($moved) { [IO.Directory]::Move($previous, $Destination) }
            Start-Panel
        } catch { $failure += "`n恢复旧版失败。备份目录为 $previous。$($_.Exception.Message)" }
    }
    [IO.File]::WriteAllText("$stem.error", $failure)
} finally {
    if ($locked) {
        [IO.File]::Delete("$stem.request")
        $mutex.ReleaseMutex()
    }
    $mutex.Dispose()
    if ($old) { $old.Dispose() }
}
if ($failure) {
    if ($closed) {
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.MessageBox]::Show($failure, 'PiDesk 更新失败') | Out-Null
    }
    exit 1
}

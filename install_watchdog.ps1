param(
    [string]$PublicUrl = "",
    [int]$IntervalMinutes = 5,
    [string]$ServiceName = "Cloudflared",
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$taskName = "YingPiBaoWatchdog"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$exePath = Join-Path $root "YingPiBaoWatchdog.exe"
$dataDir = Join-Path $root "data"
$cfgPath = Join-Path $dataDir "watchdog.json"
$statusPath = Join-Path $dataDir "watchdog_status.json"
$logPath = Join-Path $dataDir "watchdog.log"

if ($Uninstall) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    Write-Output "已卸载计划任务：$taskName"
    exit 0
}

if ($IntervalMinutes -lt 1) { $IntervalMinutes = 5 }

if (-not (Test-Path $exePath)) {
    $buildScript = Join-Path $root "build.ps1"
    if (-not (Test-Path $buildScript)) {
        throw "未找到 $exePath 或 build.ps1"
    }
    & powershell -NoProfile -ExecutionPolicy Bypass -File $buildScript
    if ($LASTEXITCODE -ne 0) {
        throw "编译失败"
    }
}

New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

$cfg = [ordered]@{
    public_health_url   = ""
    tunnel_service_name = $ServiceName
    tunnel_ready_url    = "http://127.0.0.1:20241/ready"
    local_scan_url      = "https://127.0.0.1:7666/health"
    local_web_url       = "https://localhost:8666/login"
    app_exe             = "YingPiBao.exe"
    interval_minutes    = $IntervalMinutes
    timeout_ms          = 12000
    retry_count         = 2
    retry_delay_ms      = 3000
    recover_wait_ms     = 8000
    max_log_bytes       = 2097152
}

if (Test-Path $cfgPath) {
    try {
        $existing = Get-Content -Path $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($existing) {
            if ($existing.public_health_url) { $cfg.public_health_url = [string]$existing.public_health_url }
            if ($existing.tunnel_service_name) { $cfg.tunnel_service_name = [string]$existing.tunnel_service_name }
            if ($existing.tunnel_ready_url) { $cfg.tunnel_ready_url = [string]$existing.tunnel_ready_url }
            if ($existing.local_scan_url) { $cfg.local_scan_url = [string]$existing.local_scan_url }
            if ($existing.local_web_url) { $cfg.local_web_url = [string]$existing.local_web_url }
            if ($existing.app_exe) { $cfg.app_exe = [string]$existing.app_exe }
        }
    } catch { }
}

if ($PublicUrl) { $cfg.public_health_url = $PublicUrl.Trim() }
if ($ServiceName) { $cfg.tunnel_service_name = $ServiceName.Trim() }
$cfg.interval_minutes = $IntervalMinutes

[System.IO.File]::WriteAllText($cfgPath, ($cfg | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding($false)))

$action = New-ScheduledTaskAction -Execute $exePath -WorkingDirectory $root
$startAt = (Get-Date).AddMinutes(1)
$tRepeat = New-ScheduledTaskTrigger -Once -At $startAt -RepetitionInterval (New-TimeSpan -Minutes $IntervalMinutes)
# Ensure indefinite repetition (no finite end boundary / duration)
$tRepeat.EndBoundary = $null
$tRepeat.Repetition.Duration = ""
$tRepeat.Repetition.StopAtDurationEnd = $false

$tLogon = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$tLogon.Repetition = $tRepeat.Repetition

$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 4)

Register-ScheduledTask `
    -TaskName $taskName `
    -Action $action `
    -Trigger @($tRepeat, $tLogon) `
    -Principal $principal `
    -Settings $settings `
    -Description "每 $IntervalMinutes 分钟自动检查英批宝本地服务（8666/7666）、隧道服务与公网连通性，断连自动恢复。" `
    -Force | Out-Null

Write-Output "已注册计划任务：$taskName（每 $IntervalMinutes 分钟自动执行，无窗口静默运行）"

# Immediately run once to verify
Start-ScheduledTask -TaskName $taskName
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Seconds 1
    $info = Get-ScheduledTask -TaskName $taskName
    if ($info.State -ne 'Running' -and (Test-Path $statusPath)) {
        break
    }
}

if (Test-Path $statusPath) {
    Write-Output "=== 当前巡检状态 ==="
    Get-Content -Path $statusPath -Raw -Encoding UTF8
}
if (Test-Path $logPath) {
    Write-Output "=== 最新巡检日志 ==="
    Get-Content -Path $logPath -Encoding UTF8 | Select-Object -Last 5
}

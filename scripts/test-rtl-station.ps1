#Requires -RunAsAdministrator
param([switch]$Coex)
# Use the active Windows profile. Only the local service reads its credentials.
$ErrorActionPreference = 'Stop'
$name = if ($Coex) { 'coex' } else { 'station' }
$log = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) ("nekodrop-$name-" + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '.txt')
function Report([string]$text) {
    Write-Host $text
    $stamp = if ($Coex) { [DateTime]::UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", [Globalization.CultureInfo]::InvariantCulture) } else { Get-Date -Format 'HH:mm:ss' }
    Add-Content -LiteralPath $log -Value ($stamp + ' ' + $text) -Encoding UTF8
}
function Get-RtlTimeZoneState {
    $zone = $registryZone = $offset = $auto = $location = 'unknown'
    try {
        # .NET Framework caches Local for the life of this PowerShell process.
        [TimeZoneInfo]::ClearCachedData()
        $local = [TimeZoneInfo]::Local
        if ($local.Id -match '^[a-zA-Z0-9 ._()+-]{1,128}$') { $zone = $local.Id }
        $offset = [int]($local.GetUtcOffset([DateTimeOffset]::UtcNow).TotalMinutes)
    } catch {}
    try {
        $key = [string][Microsoft.Win32.Registry]::GetValue('HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\TimeZoneInformation', 'TimeZoneKeyName', '')
        $key = $key.TrimEnd([char]0)
        if ($key -match '^[a-zA-Z0-9 ._()+-]{1,128}$') { $registryZone = $key }
    } catch {}
    try {
        $start = [Microsoft.Win32.Registry]::GetValue('HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\tzautoupdate', 'Start', $null)
        if ($start -is [int] -and $start -ge 0 -and $start -le 4) { $auto = $start }
    } catch {}
    try {
        $value = [Microsoft.Win32.Registry]::GetValue('HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location', 'Value', '')
        if ($value -in 'Allow','Deny') { $location = $value }
    } catch {}
    return "zone=[$zone] registry_zone=[$registryZone] offset_minutes=$offset tzautoupdate_start=$auto device_location=$location"
}
function Write-RtlTimeZoneSample($monitor, [string]$phase = 'sample') {
    if ($phase -eq 'sample' -and $monitor.clock.ElapsedMilliseconds -lt 1000) { return }
    $monitor.clock.Restart()
    $snapshot = Get-RtlTimeZoneState
    if ($phase -ne 'sample' -or $snapshot -cne $monitor.last) {
        Report "windows-time-zone: phase=$phase $snapshot"
        $monitor.last = $snapshot
    }
}
function Wait-RtlReportLine($pending, [datetime]$deadline, $monitor) {
    do {
        $left = [Math]::Max(1, [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        if (!$monitor) { return $pending.Wait($left) }
        Write-RtlTimeZoneSample $monitor
        # Keep the same pending read even when the radio sends nothing during a swap.
        if ($pending.Wait([Math]::Min(1000, $left))) { return $true }
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}
Write-Host '先确认电脑已连上你自己的 Wi-Fi，或者你有权测试的 Wi-Fi（WPA2 个人版、AES）。'
if ($Coex) {
    Write-Host '不用调整路由器。若电脑仍在信道 36，只用电脑即可。程序会做三次短暂换台，每次回到 36 后通过虚拟网卡从微软网站读取最多 64 KB。'
    Write-Host '若当前网络已在 6、44 或 149，程序会提示你用 iPhone 收发文件，并同时检测联网。'
} else {
    Write-Host '测试期间 Wi-Fi 图标会暂时消失。程序会检查网关和 DNS，并向 www.microsoft.com 发一个不下载网页的 HTTPS 请求。'
}
Write-Host '结束后会自动把网卡交还 Windows。想提前停止，可以直接关掉这个窗口。'
$pipe = $null
$zoneMonitor = $null
try {
    if ((Read-Host '确认测试这个 Wi-Fi 请输入 Y 并按回车；其他输入会退出') -ine 'Y') { return }
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'nekodrop', [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Impersonation)
    $pipe.Connect(5000)
    # Validate the connected endpoint before the elevated client writes any bytes.
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class RtlStationPipeOwner {
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
'@
    $service = Get-CimInstance -ClassName Win32_Service -Filter "Name='NekoDropService'"
    [uint32]$serverPid = 0
    if (!$service -or $service.State -ne 'Running' -or
        ![RtlStationPipeOwner]::GetNamedPipeServerProcessId($pipe.SafePipeHandle, [ref]$serverPid) -or
        $serverPid -ne $service.ProcessId) { throw 'service_unavailable' }
    $utf8 = [Text.UTF8Encoding]::new($false)
    $reader = [IO.StreamReader]::new($pipe, $utf8)
    $writer = [IO.StreamWriter]::new($pipe, $utf8)
    $writer.AutoFlush = $true
    $helloDeadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        $first = $reader.ReadLineAsync()
        $left = [Math]::Max(1, [int]($helloDeadline - [DateTime]::UtcNow).TotalMilliseconds)
        if (!$first.Wait($left) -or !$first.Result) { throw 'service_unavailable' }
        $state = $first.Result | ConvertFrom-Json
    } while ($state.event -ne 'state' -and [DateTime]::UtcNow -lt $helloDeadline)
    if ($state.event -ne 'state') { throw 'service_unavailable' }
    if ($Coex) {
        if ($state.rtlCoexTestProtocol -ne 1 -or $state.rtlCoexTestRevision -ne 2 -or $state.rtlCoexDdvReadback -ne $true) { throw 'install_test_build' }
        $zoneMonitor = @{ clock = [Diagnostics.Stopwatch]::StartNew(); last = $null }
        Write-RtlTimeZoneSample $zoneMonitor 'before-request'
        $writer.WriteLine('{"do":"rtl-coex-test"}')
        Report 'Coexistence test requested.'
    } else {
        if ($state.rtlStationTestProtocol -ne 1) { throw 'install_test_build' }
        $writer.WriteLine('{"do":"rtl-station-test"}')
        Report 'Station test requested.'
    }
    Write-Host '已开始。请保持窗口打开，等到屏幕上出现“已结束”。'
    $minutes = if ($Coex) { 10 } else { 5 }
    $deadline = [DateTime]::UtcNow.AddMinutes($minutes)
    while ([DateTime]::UtcNow -lt $deadline) {
        $line = $reader.ReadLineAsync()
        if (!(Wait-RtlReportLine $line $deadline $zoneMonitor)) { throw 'service_timeout' }
        if ($null -eq $line.Result) { throw 'service_unavailable' }
        $event = $line.Result | ConvertFrom-Json
        if ($event.event -eq 'log' -and ($event.line.StartsWith('rtl-sta: ') -or ($Coex -and $event.line.StartsWith('rtl-coex: ')))) {
            Report $event.line
            if ($zoneMonitor -and $event.line -eq 'rtl-sta: windows_driver_restored') {
                Write-RtlTimeZoneSample $zoneMonitor 'windows-driver-restored'
            }
            if ($event.line -like 'rtl-coex: channel-probe*') {
                Write-Host '检测到路由器在 36。请保持窗口打开，这一轮全自动，不用打开手机。'
            }
            if ($event.line -like 'rtl-coex: ready channel=*') {
                Write-Host '现在可以传文件了。打开猫头窗口，把同文件夹的 Neko-test.zip 发到 iPhone，再从手机的“文件”原样发回电脑。'
            }
        }
        if ((!$Coex -and $event.event -eq 'rtl-station-result') -or ($Coex -and $event.event -eq 'rtl-coex-result')) {
            Report ('Result: ' + $event.result)
            switch (($event.result -split ' ')[0]) {
                'busy' { Write-Host '网卡正在使用中。先在托盘暂停 AirDrop，等 Wi-Fi 恢复后再双击测试。' }
                'need_wpa2_aes_channel' { Write-Host '当前网络不符合测试条件。请连接你自己的 WPA2 个人版（AES）Wi-Fi。' }
                'need_windows_c852' { Write-Host '请让 Windows 接管 RTL8852CE 网卡，并确认已用它连上 Wi-Fi。' }
                'need_tap' { Write-Host '没有找到 nekodrop 测试用的虚拟网卡，请把日志发给开发者。' }
                'unusable_profile' { Write-Host '无法使用当前 Wi-Fi 的已保存配置，请把日志发给开发者。无需提供密码。' }
                'need_same_channel' { Write-Host '当前路由器的信道不在本次测试范围。程序已退出，请保留日志。' }
                'probe_passed' { Write-Host '三次换台后都通过同一虚拟网卡读到了网页数据。' }
                'probe_baseline_failed' { Write-Host '换台前的基准联网检查没有完成。请保留日志。' }
                'probe_network_failed' { Write-Host '回到路由器信道后，联网检查没有通过。请保留日志。' }
            }
            return
        }
    }
    throw 'service_timeout'
} catch {
    switch ($_.Exception.Message) {
        'install_test_build' { Report 'install_test_build'; Write-Host '请先安装本次网卡测试版，再运行这个文件。' }
        'service_timeout' { Report 'service_timeout'; Write-Host '测试超时，已请求结束。' }
        default { Report 'service_unavailable'; Write-Host '没有收到服务的回复，请确认本次测试版已安装并启动。' }
    }
} finally {
    if ($pipe) { $pipe.Dispose() }
    if ($zoneMonitor) {
        Write-Host '正在观察测试结束后 5 秒内的 Windows 时区变化。'
        for ($i = 0; $i -lt 5; $i++) { Start-Sleep -Seconds 1; Write-RtlTimeZoneSample $zoneMonitor }
        Write-RtlTimeZoneSample $zoneMonitor 'end-of-observation'
    }
    if (Test-Path -LiteralPath $log) { Write-Host "已结束。请把这个桌面文件发给开发者：$log" }
    [void](Read-Host '按回车关闭窗口')
}

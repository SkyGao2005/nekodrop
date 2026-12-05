# Read the real launcher's functions without opening its interactive hardware test.
$ErrorActionPreference = 'Stop'
$file = Join-Path $PSScriptRoot 'test-rtl-station.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($file, [ref]$null, [ref]$null)
foreach ($name in 'Get-RtlTimeZoneState','Write-RtlTimeZoneSample','Wait-RtlReportLine') {
    $functionAst = $ast.EndBlock.Statements | Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -eq $name }
    . ([scriptblock]::Create($functionAst.Extent.Text))
}
$real = Get-RtlTimeZoneState
if ($real -notmatch '^zone=\[[^\]]+\] registry_zone=\[[^\]]+\] offset_minutes=-?[0-9]+ tzautoupdate_start=(?:[0-4]|unknown) device_location=(?:Allow|Deny|unknown)$') {
    throw 'The Windows time zone snapshot is missing or has unexpected fields.'
}

# Simulate a jump and a reversal while the same pipe read is silent.
$states = [Collections.Generic.Queue[string]]::new()
foreach ($value in 'UTC+08','UTC-08','UTC+08') { $states.Enqueue($value) }
$quiet = [Threading.Tasks.TaskCompletionSource[string]]::new()
function Get-RtlTimeZoneState {
    if (!$states.Count) { return 'UTC+08' }
    $value = $states.Dequeue()
    if (!$states.Count) { $quiet.SetResult('line') }
    return $value
}
$records = [Collections.Generic.List[string]]::new()
function Report([string]$text) { $records.Add($text) }
$monitor = @{ clock = [Diagnostics.Stopwatch]::StartNew(); last = $null }
Write-RtlTimeZoneSample $monitor 'before-request'
if (!(Wait-RtlReportLine $quiet.Task ([datetime]::UtcNow.AddSeconds(15)) $monitor)) { throw 'A completed pipe read timed out.' }
Write-RtlTimeZoneSample $monitor 'end-of-observation'
if (($records -join '|') -ne 'windows-time-zone: phase=before-request UTC+08|windows-time-zone: phase=sample UTC-08|windows-time-zone: phase=sample UTC+08|windows-time-zone: phase=end-of-observation UTC+08') {
    throw 'Time zone changes were lost or repeated during a silent read.'
}
Write-Output 'Time zone snapshots and changes during a silent read passed.'

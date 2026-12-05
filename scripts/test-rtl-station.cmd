@echo off
setlocal
set "NEKO_RTL_TEST=%~dp0test-rtl-station.ps1"
if not exist "%NEKO_RTL_TEST%" (
  echo Put both test-rtl-station files in the same folder.
  pause
  exit /b 1
)
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "try { $script = [char]34 + $env:NEKO_RTL_TEST + [char]34; Start-Process -Wait -Verb RunAs -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList ('-NoProfile -ExecutionPolicy Bypass -File ' + $script) } catch { Write-Host 'The test did not start.'; Read-Host 'Press Enter' }"

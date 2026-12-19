@echo off
setlocal
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
set "MAESTRO_REPORT_DIR=%~dp0"
echo Checking Windows System events for blocked device removals...
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "$name = 'MaestroRemovalCheck-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.txt';" ^
  "$report = Join-Path $env:MAESTRO_REPORT_DIR $name;" ^
  "try {" ^
  "  $events = @(Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-Kernel-PnP'; Id=225} -MaxEvents 100);" ^
  "} catch {" ^
  "  if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { $events = @() } else { Write-Host $_.Exception.Message; exit 1 }" ^
  "};" ^
  "$hits = @($events | Where-Object { $_.Message -match 'HIDCLASS|HIDMaestro|HM_100F4FCF|HM_11269F8D|HM_12CAB708' });" ^
  "$lines = @('Maestro device removal check', ('Generated: ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')), ('Kernel-PnP Event 225 records checked: ' + $events.Count), ('Matching records: ' + $hits.Count), '');" ^
  "if ($hits.Count) { $lines += ($hits | Format-List TimeCreated, Message | Out-String -Width 4096) } else { $lines += 'No matching Event 225 records found. This does not rule out an open device handle.' };" ^
  "try { $lines | Set-Content -LiteralPath $report -Encoding UTF8 } catch { $report = Join-Path $env:TEMP $name; $lines | Set-Content -LiteralPath $report -Encoding UTF8 };" ^
  "Write-Host ('Matching events: ' + $hits.Count); Write-Host ('Report saved to: ' + $report);"
set "result=%errorlevel%"
if not "%result%"=="0" echo Could not complete the check. Try running as administrator.
if /i not "%~1"=="--no-pause" pause
exit /b %result%

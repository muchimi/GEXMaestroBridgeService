param(
 [Parameter(Mandatory)][string]$InstallDir,
 [ValidateSet('prepare','rollback','complete')][string]$Action,
 [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference='Stop'
$service='GEXMaestroBridgeService'
$stateDir=Join-Path $env:ProgramData 'GEXMaestroBridge\upgrade'
$stateFile=Join-Path $stateDir 'state.json'
$definitionsDir=Join-Path $env:ProgramData 'MaestroOscService'
$definitionsBackup=Join-Path $stateDir 'definitions'
$catalogs=@('devices.json','devices.mock.json')
# The bridge host allows up to 180 seconds to shut down.
$stopTimeout=[TimeSpan]::FromSeconds(195)

function BackupDefinitions {
 New-Item -ItemType Directory -Path $definitionsBackup -Force | Out-Null
 foreach($catalog in $catalogs) {
  $path=Join-Path $definitionsDir $catalog
  $backup=Join-Path $definitionsBackup $catalog
  if(Test-Path -LiteralPath $path -PathType Leaf) {
   Copy-Item -LiteralPath $path -Destination $backup -Force
  } elseif(Test-Path -LiteralPath $backup -PathType Leaf) {
   Remove-Item -LiteralPath $backup -Force
  }
 }
}

function RestoreMissingDefinitions {
 foreach($catalog in $catalogs) {
  $backup=Join-Path $definitionsBackup $catalog
  $path=Join-Path $definitionsDir $catalog
  if((Test-Path -LiteralPath $backup -PathType Leaf) -and -not (Test-Path -LiteralPath $path)) {
   New-Item -ItemType Directory -Path $definitionsDir -Force | Out-Null
   [IO.File]::Copy($backup,$path)
  }
 }
}

function StopBridge($svc, [string]$directory) {
 $elapsed=[Diagnostics.Stopwatch]::StartNew()
 $serviceStopping=$svc -and $svc.Status -ne 'Stopped'
 if($serviceStopping) {
  try {
   if($svc.Status -eq 'StartPending') {
    $svc.WaitForStatus('Running',($stopTimeout - $elapsed.Elapsed))
   }
   if($svc.Status -ne 'StopPending') {
    Stop-Service -InputObject $svc -NoWait -ErrorAction Stop
   }
   $svc.WaitForStatus('Stopped',($stopTimeout - $elapsed.Elapsed))
  } catch {
   throw "Could not stop the GEX Maestro Bridge service. $($_.Exception.Message)"
  }
 }

 $exe=Join-Path $directory 'GEXMaestroBridgeService.exe'
 # The service can report Stopped before its process releases the installed files.
 while($true) {
  $processes=@(Get-CimInstance Win32_Process -Filter "Name = 'GEXMaestroBridgeService.exe'" | Where-Object { $_.ExecutablePath -eq $exe })
  if(-not $processes.Count) { return }
  if(-not $serviceStopping -or $elapsed.Elapsed -ge $stopTimeout) { break }
  Start-Sleep -Milliseconds 250
 }
 throw "The bridge executable is still running at '$exe'. Close any bridge console instance in the installation folder and try again."
}
function StartBridge {
 $svc=Get-Service $service -ErrorAction Stop
 if($svc.Status -eq 'StopPending') {
  $svc.WaitForStatus('Stopped',$stopTimeout)
 }
 if($svc.Status -eq 'Stopped') { Start-Service $service }
 $svc.WaitForStatus('Running',[TimeSpan]::FromSeconds(60))
 # SCM can report Running before the bridge's background initialization fails.
 for($i=0; $i -lt 8; $i++) {
  Start-Sleep -Milliseconds 250
  $svc.Refresh()
  if($svc.Status -ne 'Running') { throw "The GEX Maestro Bridge service stopped during startup (status: $($svc.Status)). Check the Windows Application event log." }
 }
}
function ShouldStartBridge($state) {
 if($state.PSObject.Properties['RestartService']) { return $state.RestartService }
 # Older installers stored only the previous running state.
 $svc=Get-Service $service -ErrorAction SilentlyContinue
 return $state.WasRunning -or ($svc -and $svc.StartType -eq 'Automatic')
}
if($Action -eq 'prepare') {
 if((Test-Path $stateFile) -and -not (Test-Path (Join-Path $stateDir 'backup'))) { Remove-Item $stateFile -Force }
 if(Test-Path $stateFile) { throw 'An earlier upgrade is pending. Resolve or roll it back first.' }
 $existing=Join-Path $InstallDir 'GEXMaestroBridgeService.exe'
 if(-not (Test-Path $existing)) { exit 0 }
 $oldVersion=(& $existing --version | Select-Object -Last 1).Trim()
 if($LASTEXITCODE -ne 0 -or $oldVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Cannot determine installed bridge version.' }
 if([version]$Version -lt [version]$oldVersion) { throw "Refusing downgrade ($oldVersion -> $Version)." }
 $svc=Get-Service $service -ErrorAction SilentlyContinue
 $wasRunning=$svc -and $svc.Status -in @('Running','StartPending')
 $restartService=$wasRunning -or ($svc -and $svc.StartType -eq 'Automatic')
 try {
  StopBridge $svc $InstallDir
  New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
  $backup=Join-Path $stateDir 'backup'
  if(Test-Path $backup) { Remove-Item $backup -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $backup | Out-Null
  Copy-Item (Join-Path $InstallDir '*') $backup -Recurse -Force
  BackupDefinitions
  $stateTemp=Join-Path $stateDir 'state.tmp'
  @{WasRunning=$wasRunning;RestartService=$restartService;OldVersion=$oldVersion;InstallDir=$InstallDir} | ConvertTo-Json | Set-Content $stateTemp -Encoding UTF8
  Move-Item -LiteralPath $stateTemp -Destination $stateFile
 } catch {
  if($wasRunning) {
   try { StartBridge } catch { Write-Warning "Could not restore the bridge service after preparation failed. $($_.Exception.Message)" }
  }
  throw
 }
} elseif($Action -eq 'rollback') {
 if(-not (Test-Path $stateFile)) { exit 0 }
 $state=Get-Content $stateFile -Raw | ConvertFrom-Json
 StopBridge (Get-Service $service -ErrorAction SilentlyContinue) $state.InstallDir
 Copy-Item (Join-Path $stateDir 'backup\*') $state.InstallDir -Recurse -Force
 RestoreMissingDefinitions
 if(ShouldStartBridge $state) { StartBridge }
 Remove-Item $stateDir -Recurse -Force
} elseif($Action -eq 'complete') {
 if(-not (Test-Path $stateFile)) { throw 'Bridge upgrade preparation state is missing.' }
 $state=Get-Content $stateFile -Raw | ConvertFrom-Json
 RestoreMissingDefinitions
 if(ShouldStartBridge $state) { StartBridge }
 Remove-Item $stateDir -Recurse -Force
}

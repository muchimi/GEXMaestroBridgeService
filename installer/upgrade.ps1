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
 if($svc -and $svc.Status -ne 'Stopped') {
  try {
   if($svc.Status -ne 'StopPending') {
    Stop-Service -InputObject $svc -NoWait -ErrorAction Stop
   }
   $svc.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(60))
  } catch {
   throw "Could not stop the GEX Maestro Bridge service. $($_.Exception.Message)"
  }
 }
 $exe=Join-Path $directory 'GEXMaestroBridgeService.exe'
 $processes=@(Get-CimInstance Win32_Process -Filter "Name = 'GEXMaestroBridgeService.exe'" | Where-Object { $_.ExecutablePath -eq $exe })
 if($processes.Count) { throw 'The bridge executable is still running. Close any bridge console instance in the installation folder and try again.' }
}
function StartBridge {
 $svc=Get-Service $service -ErrorAction Stop
 if($svc.Status -eq 'StopPending') {
  $svc.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(60))
 }
 if($svc.Status -eq 'Stopped') { Start-Service $service }
 $svc.WaitForStatus('Running',[TimeSpan]::FromSeconds(60))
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
 try {
  StopBridge $svc $InstallDir
  New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
  $backup=Join-Path $stateDir 'backup'
  if(Test-Path $backup) { Remove-Item $backup -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $backup | Out-Null
  Copy-Item (Join-Path $InstallDir '*') $backup -Recurse -Force
  BackupDefinitions
  $stateTemp=Join-Path $stateDir 'state.tmp'
  @{WasRunning=$wasRunning;OldVersion=$oldVersion;InstallDir=$InstallDir} | ConvertTo-Json | Set-Content $stateTemp -Encoding UTF8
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
 if($state.WasRunning) { StartBridge }
 Remove-Item $stateDir -Recurse -Force
} elseif($Action -eq 'complete') {
 if(-not (Test-Path $stateFile)) { throw 'Bridge upgrade preparation state is missing.' }
 $state=Get-Content $stateFile -Raw | ConvertFrom-Json
 RestoreMissingDefinitions
 $svc=Get-Service $service -ErrorAction SilentlyContinue
 if($svc -and ($state.WasRunning -or $svc.StartType -eq 'Automatic')) { StartBridge }
 Remove-Item $stateDir -Recurse -Force
}

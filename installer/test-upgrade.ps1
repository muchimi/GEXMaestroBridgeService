# Run with Windows PowerShell 5.1. Service and process operations are mocked.
$ErrorActionPreference = 'Stop'
$upgrade = Join-Path $PSScriptRoot 'upgrade.ps1'
$originalProgramData = $env:ProgramData
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$stage = Join-Path $temp ('bridge-upgrade-test-' + [guid]::NewGuid().ToString('N'))
$mock = @{Service=$null; Starts=0; ProcessPolls=0; FailStartup=$false; ExecutablePath=$null}

function Get-Service { param($Name, $ErrorAction) $mock.Service }
function Stop-Service { param($InputObject, [switch]$NoWait, $ErrorAction) $InputObject.Status = 'StopPending' }
function Start-Service {
    param($Name)
    $mock.Starts++
    $mock.Service.Status = 'StartPending'
}
function Get-CimInstance {
    param($ClassName, $Filter)
    if ($mock.ProcessPolls-- -gt 0) { [pscustomobject]@{ExecutablePath = $mock.ExecutablePath} }
}
function Start-Sleep { param($Milliseconds) }

function Assert-True($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Reset-Service($Status, $StartType) {
    $mock.Starts = 0
    $mock.ProcessPolls = 0
    $mock.FailStartup = $false
    $mock.Service = [pscustomobject]@{Status=$Status; StartType=$StartType; StopWait=0}
    $mock.Service | Add-Member ScriptMethod WaitForStatus {
        param($Status, $Timeout)
        if ($Status -eq 'Stopped') { $this.StopWait = $Timeout.TotalSeconds }
        $this.Status = $Status
    }
    $mock.Service | Add-Member ScriptMethod Refresh ({
        if ($mock.FailStartup) { $this.Status = 'Stopped' }
    }.GetNewClosure())
}

try {
    $installDir = Join-Path $stage 'install'
    $env:ProgramData = Join-Path $stage 'data'
    New-Item -ItemType Directory -Path $installDir, $env:ProgramData | Out-Null
    $exe = Join-Path $installDir 'GEXMaestroBridgeService.exe'
    $mock.ExecutablePath = $exe
    $payload = Join-Path $installDir 'payload.txt'
    $state = Join-Path $env:ProgramData 'GEXMaestroBridge\upgrade\state.json'
    Add-Type -TypeDefinition @'
public static class BridgeVersionStub {
    public static void Main() { System.Console.WriteLine("1.0.0"); }
}
'@ -OutputAssembly $exe -OutputType ConsoleApplication

    Reset-Service Running Manual
    $mock.ProcessPolls = 2
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action prepare
    Assert-True ($mock.Service.StopWait -ge 180 -and $mock.ProcessPolls -lt 0) 'Allow graceful shutdown and wait for the service process to release its files.'
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action complete
    Assert-True ($mock.Service.Status -eq 'Running' -and $mock.Starts -eq 1 -and -not (Test-Path $state)) 'Restart a previously running manual service before completing.'

    Reset-Service Stopped Automatic
    Set-Content -LiteralPath $payload -Value 'original'
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action prepare
    Set-Content -LiteralPath $payload -Value 'updated'
    $mock.FailStartup = $true
    $completionError = $null
    try { & $upgrade -InstallDir $installDir -Version 1.0.1 -Action complete }
    catch { $completionError = $_ }
    Assert-True ($completionError -match 'stopped during startup' -and (Test-Path $state)) 'Treat an early service exit as a failed upgrade and retain the backup.'
    $mock.FailStartup = $false
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action rollback
    Assert-True ((Get-Content -LiteralPath $payload) -eq 'original' -and $mock.Service.Status -eq 'Running' -and $mock.Starts -eq 2) 'Restore the original files and start the restored automatic service.'

    Reset-Service Stopped Manual
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action prepare
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action complete
    Assert-True ($mock.Service.Status -eq 'Stopped' -and $mock.Starts -eq 0) 'Preserve a stopped manual service.'

    $mock.Service = $null
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action prepare
    & $upgrade -InstallDir $installDir -Version 1.0.1 -Action complete
    Assert-True ($mock.Starts -eq 0 -and -not (Test-Path $state)) 'Complete a console upgrade without starting or creating a service.'
} finally {
    $env:ProgramData = $originalProgramData
    if (Test-Path -LiteralPath $stage) {
        $resolved = (Resolve-Path -LiteralPath $stage).ProviderPath
        if ([IO.Path]::GetDirectoryName($resolved) -eq $temp.TrimEnd('\') -and
            [IO.Path]::GetFileName($resolved) -match '^bridge-upgrade-test-[a-f0-9]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
Write-Host 'Bridge upgrade lifecycle checks passed.'

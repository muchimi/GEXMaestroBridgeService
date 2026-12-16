param(
    [Parameter(Mandatory)][string]$InstallDir,
    [switch]$RestartRunningService
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $InstallDir 'GEXMaestroBridgeService.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing Bridge executable: $exe" }

# The running Bridge owns its definitions catalog. It consumes this request
# after loading the catalog and uses its usual create/activate path.
$request = Join-Path $InstallDir 'gex-rail.install'
if (-not [IO.File]::Exists($request)) {
    [IO.File]::Open($request, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write).Dispose()
}

if ($RestartRunningService) {
    $service = Get-Service -Name 'GEXMaestroBridgeService' -ErrorAction SilentlyContinue
    if ($service -and $service.Status -eq 'Running') {
        $registration = Get-CimInstance Win32_Service -Filter "Name='GEXMaestroBridgeService'"
        if ($registration.PathName -match '^\s*"([^"]+\.exe)"|^\s*(.+?\.exe)(?:\s|$)') {
            $registeredExe = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
            $registeredExe = [Environment]::ExpandEnvironmentVariables($registeredExe)
            if ([IO.Path]::GetFullPath($registeredExe) -eq [IO.Path]::GetFullPath($exe)) {
                Restart-Service -InputObject $service
                $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
            }
        }
    }
}

# Deskbridge smoke test: starts the real app for a few seconds and checks that it stays open
# and logs no errors. It uses your own Deskbridge data folder, as a normal start does.
#
# Usage:
#   pwsh tools/smoke-test.ps1                 # uses the Debug build
#   pwsh tools/smoke-test.ps1 -Config Release # uses the Release build
#
# Exit codes:
#   0 = the app was still running after TimeoutSeconds and logged no errors
#   1 = the app is not built, is already open, or closed by itself
#   2 = the app logged an error or printed an exception

param(
    [string]$Config = 'Debug',
    [int]$TimeoutSeconds = 5,
    [string]$TargetFramework = 'net10.0-windows',
    [string]$LogDirectory = (Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Deskbridge/logs')
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$exePath  = Join-Path $repoRoot "src/Deskbridge/bin/$Config/$TargetFramework/Deskbridge.exe"

if (-not (Test-Path $exePath)) {
    Write-Host "Not built: $exePath. Run 'dotnet build -c $Config' first."
    exit 1
}

# Only one Deskbridge runs at a time, so a second one would close again at once. It may have
# sessions open, so it is not closed from here.
if (Get-Process -Name Deskbridge -ErrorAction SilentlyContinue) {
    Write-Host 'Deskbridge is already open. Close it first.'
    exit 1
}

# What was in the logs before this start does not count.
$linesBefore = @{}
Get-ChildItem $LogDirectory -Filter '*.log' -ErrorAction SilentlyContinue |
    ForEach-Object { $linesBefore[$_.FullName] = @(Get-Content $_.FullName).Count }

$stdoutPath = [System.IO.Path]::GetTempFileName()
$stderrPath = [System.IO.Path]::GetTempFileName()

Write-Host "Starting $exePath"
$proc = Start-Process -FilePath $exePath -PassThru -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
$closedByItself = $proc.WaitForExit($TimeoutSeconds * 1000)
if (-not $closedByItself) {
    $proc.Kill()
    $proc.WaitForExit(5000) | Out-Null
}

$output = @(Get-Content $stdoutPath, $stderrPath -ErrorAction SilentlyContinue)
Remove-Item $stdoutPath, $stderrPath -ErrorAction SilentlyContinue

$logged = @(Get-ChildItem $LogDirectory -Filter '*.log' -ErrorAction SilentlyContinue | ForEach-Object {
    Get-Content $_.FullName | Select-Object -Skip ([int]$linesBefore[$_.FullName])
})

$problems = @($logged | Where-Object { $_ -match '\[(ERR|FTL)\]' }) +
            @($output | Where-Object { $_ -match 'Unhandled exception|System\.\w+Exception|at Deskbridge\.' })
if ($problems) {
    Write-Host 'Errors:'
    $problems | ForEach-Object { Write-Host "  $_" }
    exit 2
}
if ($closedByItself) {
    Write-Host "Deskbridge closed by itself within $TimeoutSeconds seconds, with exit code $($proc.ExitCode)."
    exit 1
}
if (-not $logged) {
    Write-Host "Nothing was logged in $LogDirectory, so the app did not get far enough to be checked."
    exit 1
}

Write-Host "Passed: Deskbridge ran for $TimeoutSeconds seconds and logged no errors."
exit 0

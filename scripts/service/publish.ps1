<#
.SYNOPSIS
    Publishes MatryoshkaMind as the MatryoshkaMind service (see README.md): stops the service if it's running,
    publishes a Release build to <Root>\app, and starts the service again if it was running. A stopped service
    stays stopped. No elevation needed once install-service.ps1 has run.

.PARAMETER Root
    Where the published app lives (default C:\MatryoshkaMind).

.PARAMETER NoStart
    Leave it stopped afterwards, even if it was running.

.PARAMETER Force
    Publish even while answers are being generated (they're saved as Stopped, with Regenerate). Without it, the
    publish waits for running answers to finish and gives up, changing nothing, if they don't.

.PARAMETER WaitForJobsSeconds
    How long to wait for running answers before giving up (default 120).

.EXAMPLE
    .\scripts\service\publish.ps1
#>
param(
    [string]$Root = 'C:\MatryoshkaMind',
    [switch]$NoStart,
    [switch]$Force,
    [int]$WaitForJobsSeconds = 120
)

$ErrorActionPreference = 'Stop'

$serviceName = 'MatryoshkaMind'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$project = Join-Path $repo 'src\MatryoshkaMind'
$app = Join-Path $Root 'app'
$exe = Join-Path $app 'MatryoshkaMind.exe'

$service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
# The service's process, by id: a non-elevated shell can't read a service process's path, and the process
# outlives the moment the service reports Stopped by a second or two (it would lock the files being replaced).
$servicePid = (Get-CimInstance Win32_Service -Filter "Name='$serviceName'" -ErrorAction SilentlyContinue).ProcessId
# Don't cut off an answer that's being written: wait for running Claude jobs (the service's claude.exe children).
if ($servicePid -and -not $Force) {
    $busy = { @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$servicePid AND Name='claude.exe'") }
    $deadline = (Get-Date).AddSeconds($WaitForJobsSeconds)
    $jobs = & $busy
    if ($jobs.Count -gt 0) { Write-Host "Waiting for $($jobs.Count) running answer(s) to finish (up to $WaitForJobsSeconds s; -Force skips this)..." }
    while ($jobs.Count -gt 0 -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        $jobs = & $busy
    }
    if ($jobs.Count -gt 0) {
        throw "MatryoshkaMind is still generating $($jobs.Count) answer(s); nothing was changed. Try again shortly, or use -Force (they'd be saved as Stopped, with Regenerate)."
    }
}
$running = @(Get-CimInstance Win32_Process -Filter "Name='MatryoshkaMind.exe'" | Where-Object { $_.ExecutablePath -eq $exe })
$wasRunning = ($service -and $service.Status -ne 'Stopped') -or $running.Count -gt 0
if ($service -and $service.Status -ne 'Stopped') {
    Write-Host "Stopping $serviceName..."
    try {
        $service.Stop()
    }
    catch {
        throw "Couldn't stop $serviceName ($($_.Exception.GetBaseException().Message)). Run this elevated, or reinstall with install-service.ps1, which lets your account."
    }
    $stopwatch = [Diagnostics.Stopwatch]::StartNew()
    # A stop is graceful: running Claude jobs are stopped and saved (a few seconds at most).
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    if ($servicePid) { Wait-Process -Id $servicePid -Timeout 30 -ErrorAction SilentlyContinue }
    Write-Host ("Stopped in {0:0.0} s." -f $stopwatch.Elapsed.TotalSeconds)
}
# Anything else running the published exe (by path, so a dev instance isn't touched) would lock its files.
Get-CimInstance Win32_Process -Filter "Name='MatryoshkaMind.exe'" | Where-Object { $_.ExecutablePath -eq $exe } | ForEach-Object {
    Stop-Process -Id $_.ProcessId -Force
    Wait-Process -Id $_.ProcessId -Timeout 30 -ErrorAction SilentlyContinue
}

New-Item -ItemType Directory -Force -Path $Root, $app | Out-Null

# Built under <Root>\build rather than the project's bin\, which Visual Studio may hold while debugging.
Write-Host "Publishing to $app..."
dotnet publish (Join-Path $project 'MatryoshkaMind.csproj') -c Release -o $app "-p:BaseOutputPath=$(Join-Path $Root 'build')\"
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }

if (-not $service) {
    Write-Host "There's no $serviceName service yet: run scripts\service\install-service.ps1 (elevated) next (see README.md)."
}
elseif (-not $wasRunning -or $NoStart) {
    Write-Host "Leaving $serviceName stopped."
}
else {
    Write-Host "Starting $serviceName again..."
    $service.Start()
    $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
    Write-Host "Running: http://localhost:5217"
}

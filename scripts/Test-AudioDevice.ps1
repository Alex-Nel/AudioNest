param(
    [Parameter(Mandatory)][ValidateSet("Playback", "Capture")][string]$Mode,
    [ValidateRange(10, 28800)][int]$Seconds = 60
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$oldMode = $env:AUDIONEST_PHYSICAL_DEVICE
$oldDuration = $env:AUDIONEST_DEVICE_SECONDS
try {
    $env:AUDIONEST_PHYSICAL_DEVICE = if ($Mode -eq "Capture") { "Capture" } else { "Playback" }
    $env:AUDIONEST_DEVICE_SECONDS = "$Seconds"
    & dotnet test "$root/tests/AudioNest.Tests" -c Release --filter "FullyQualifiedName~DeviceEnduranceTests" -v:minimal
    if ($LASTEXITCODE) { throw "Device endurance check failed." }
}
finally {
    $env:AUDIONEST_PHYSICAL_DEVICE = $oldMode
    $env:AUDIONEST_DEVICE_SECONDS = $oldDuration
}

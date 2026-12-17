param(
    [ValidateRange(1, 86400)][int]$AudioSeconds = 60,
    [string]$Output = "",
    [string]$Baseline = "",
    [ValidateRange(1, 1000)][int]$ThresholdPercent = 25,
    [switch]$FailOnRegression
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
if (!$Output) {
    $Output = Join-Path $root "artifacts/health/$(Get-Date -Format yyyyMMdd-HHmmss-fff).csv"
}
$Output = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $Output) { throw "Choose a new report path; existing reports are never overwritten." }
if ($Baseline) { $previous = Import-Csv -LiteralPath $Baseline }

# Run in a dedicated test host. Profiling and the isolated allocation suite
# must not compete with a functional suite or native publication.
$oldReport = $env:AUDIONEST_METRICS
$oldSeconds = $env:AUDIONEST_AUDIO_SECONDS
$partial = "$Output.$([Guid]::NewGuid().ToString('N')).partial"
try {
    New-Item -ItemType Directory -Force -Path (Split-Path $Output -Parent) | Out-Null
    Set-Content -LiteralPath $partial -Value "Metric,Value,Unit" -Encoding ASCII
    $env:AUDIONEST_METRICS = $partial
    $env:AUDIONEST_AUDIO_SECONDS = "$AudioSeconds"
    & dotnet test "$root/tests/AudioNest.Tests" -c Release --filter "FullyQualifiedName~AudioWorkloadTests" -v:q
    if ($LASTEXITCODE) { throw "Audio workload failed." }
    $rows = Import-Csv -LiteralPath $partial
    if ("cycle-100.handles" -notin $rows.Metric -or "callback.on" -notin $rows.Metric) {
        throw "Incomplete audio measurements."
    }
    Move-Item -LiteralPath $partial -Destination $Output
}
finally {
    $env:AUDIONEST_METRICS = $oldReport
    $env:AUDIONEST_AUDIO_SECONDS = $oldSeconds
    if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
}

Write-Host "Audio report: $Output"
$rows | Where-Object Metric -Match '^(callback|cycle|simulation|lifecycle|import|export|sparse.100000)' | Format-Table
if (!$Baseline) { return }

# Compare like units only. Simulation elapsed time depends on the requested
# duration, so exclude it along with workload counts and process snapshots.
$prior = @{}
foreach ($row in $previous) { $prior[$row.Metric] = $row }
$changes = foreach ($row in $rows) {
    if ($row.Unit -notin "ms", "us", "ns" -and $row.Metric -notlike "*.allocated") { continue }
    $old = $prior[$row.Metric]
    if (!$old -or $old.Unit -ne $row.Unit) { throw "Incompatible baseline: $($row.Metric)" }
    $before = [double]$old.Value
    $after = [double]$row.Value
    [PSCustomObject]@{
        Metric = $row.Metric
        Unit = $row.Unit
        Before = $before
        After = $after
        DeltaPercent = $(if ($before) { [Math]::Round(100 * ($after / $before - 1), 2) })
        Regression = ($after -gt $before * (1 + $ThresholdPercent / 100))
    }
}
$changes | Export-Csv -LiteralPath "$Output.comparison.csv" -NoTypeInformation
$regressions = @($changes | Where-Object Regression)
if ($regressions.Count) {
    $regressions | Format-Table
    if ($FailOnRegression) { throw "$($regressions.Count) measurements exceeded the threshold." }
}

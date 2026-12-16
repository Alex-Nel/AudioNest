param(
    [string]$Workspace = (Join-Path $env:LOCALAPPDATA "Temp/opencode/audionest-native-plugin-tests"),
    [string]$Scanner = "",
    [ValidateRange(1, 100)][int]$EditorCycles = 1
)
$ErrorActionPreference = "Stop"
$repository = Split-Path $PSScriptRoot -Parent
$source = Join-Path $Workspace "PluginUI"
$fixtures = Join-Path $Workspace "fixtures"
# Pin the upstream native fixtures so test behavior does not drift with PluginUI's default branch.
$revision = "bc3041461bfbd65e32c8b8bc753f5de56968f1e0"
function Run([string]$Executable, [string[]]$Arguments) {
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable failed ($LASTEXITCODE)" }
}
New-Item -ItemType Directory -Force -Path $Workspace | Out-Null
if (!(Test-Path (Join-Path $source ".git"))) {
    Run "git" @("clone", "--no-checkout", "https://github.com/asm8086/PluginUI.git", $source)
}
Run "git" @("-C", $source, "checkout", "--detach", $revision)
Run "dotnet" @("publish", "$source/tests/PluginUI.Host.TestGain/PluginUI.Host.TestGain.csproj",
    "-c", "Release", "-r", "win-x64", "-p:PublishAot=true", "-p:IlcInstructionSet=x86-64", "-o", "$fixtures/vst3")
Run "dotnet" @("publish", "$source/tests/PluginUI.Host.TestVst2/PluginUI.Host.TestVst2.csproj",
    "-c", "Release", "-r", "win-x64", "-p:IlcInstructionSet=x86-64", "-o", "$fixtures/vst2")
Run "dotnet" @("build", "$repository/AudioNest.sln", "-c", "Release")
$oldFixtures = $env:AUDIONEST_VST_FIXTURES
$oldScanner = $env:AUDIONEST_PLUGIN_SCANNER
$oldCycles = $env:AUDIONEST_EDITOR_CYCLES
# Scope fixture/scanner overrides to this run; keep the caller's environment intact.
try {
    $env:AUDIONEST_VST_FIXTURES = $fixtures
    if ($Scanner) { $env:AUDIONEST_PLUGIN_SCANNER = (Resolve-Path $Scanner).Path }
    Run "dotnet" @("test", "$repository/AudioNest.sln", "-c", "Release", "--no-build",
        "--filter", "Category!=AudioAllocation", "--logger", "console;verbosity=minimal")
    Run "dotnet" @("test", "$repository/AudioNest.sln", "-c", "Release", "--no-build",
        "--filter", "Category=AudioAllocation", "--settings", "$repository/tests/AudioNest.Tests/Allocation.runsettings",
        "--logger", "console;verbosity=minimal")
    Run "dotnet" @("publish", "$repository/tests/AudioNest.PluginSmoke/AudioNest.PluginSmoke.csproj",
        "-c", "Release", "-r", "win-x64", "-p:PublishAot=true", "-o", "$fixtures/smoke")
    $env:AUDIONEST_EDITOR_CYCLES = "$EditorCycles"
    Run "$fixtures/smoke/AudioNest.PluginSmoke.exe" @($fixtures)
}
finally {
    $env:AUDIONEST_VST_FIXTURES = $oldFixtures
    $env:AUDIONEST_PLUGIN_SCANNER = $oldScanner
    $env:AUDIONEST_EDITOR_CYCLES = $oldCycles
}

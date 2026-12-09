param(
    [ValidateSet("x64", "ARM64")]
    [string]$Platform = $(if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64") { "ARM64" } else { "x64" }),
    [switch]$Background,
    [string[]]$AppArgs = @()
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "src\App\Resesh.App.csproj"

$launchArgs = @("--demo")
if ($Background) {
    $launchArgs += "--background"
}
if ($AppArgs.Count -gt 0) {
    $launchArgs += $AppArgs
}

& winapp run $project --arch $Platform.ToLowerInvariant() -p "Platform=$Platform" -- @launchArgs
exit $LASTEXITCODE

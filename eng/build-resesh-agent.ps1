# Builds the experimental resesh session agent from the commit pinned in
# eng/resesh-agent.json. Its source and build tools live in bpbp-boop/resesh-agent.
# Output: .artifacts/resesh-agent/<arch>/resesh-agent and agent-manifest.json.
param(
    [ValidateSet('x86_64', 'aarch64')]
    [string[]]$Architecture = @('x86_64', 'aarch64'),
    [string]$BuildRoot = $(Join-Path $PSScriptRoot '..\.artifacts\resesh-agent-build'),
    [string]$OutputDir = $(Join-Path $PSScriptRoot '..\.artifacts\resesh-agent'),
    [string]$Blood = '',
    [string]$Zig = ''
)
$ErrorActionPreference = 'Stop'

$pin = Get-Content (Join-Path $PSScriptRoot 'resesh-agent.json') -Raw | ConvertFrom-Json
New-Item -ItemType Directory -Force $BuildRoot, $OutputDir | Out-Null
$BuildRoot = (Resolve-Path $BuildRoot).Path
$OutputDir = (Resolve-Path $OutputDir).Path

# Verify the source before running its build. Extract over the same revision so
# the compiler and libghostty caches under its .artifacts survive local rebuilds.
$archive = Join-Path $BuildRoot "$($pin.commit).tar.gz"
if (!(Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest "https://codeload.github.com/$($pin.repository)/tar.gz/$($pin.commit)" -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $pin.archiveSha256) {
    Remove-Item -LiteralPath $archive
    throw 'resesh-agent source archive failed SHA-256 verification'
}
& tar -xzf $archive -C $BuildRoot
if ($LASTEXITCODE -ne 0) { throw 'resesh-agent source extraction failed' }
$build = Join-Path $BuildRoot "resesh-agent-$($pin.commit)/build.ps1"
& $build -OutDir $OutputDir -Architecture $Architecture -Blood $Blood -Zig $Zig
if ($LASTEXITCODE -ne 0) { throw 'resesh-agent build failed' }

$manifest = Join-Path $OutputDir 'agent-manifest.json'
if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { throw 'resesh-agent build wrote no manifest' }
$built = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
if ($built.version -ne $pin.version) { throw "resesh-agent manifest version $($built.version), expected $($pin.version)" }
Write-Host "experimental resesh-agent $($built.version) -> $OutputDir"

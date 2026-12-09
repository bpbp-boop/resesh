# Prepares the libghostty-vt terminal surface's native DLLs using eng/ghostty-vt.json:
# ghostty-vt.dll (the upstream Windows release) and reseshvt.dll (our shim in
# src/Terminal/Native/Shim). Output: .artifacts/ghostty-vt/<arch>/, which the Terminal
# project links into the app output when present.
#
# -BuildRoot holds Zig, the downloaded Windows SDK and the shim's compiler cache.
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture = 'x64',
    [string]$BuildRoot = $(if ($env:RESESH_GHOSTTY_BUILD_ROOT) { $env:RESESH_GHOSTTY_BUILD_ROOT } else { Join-Path $PSScriptRoot '..\.artifacts\ghostty-build' }),
    [string]$OutputDir = '',
    [switch]$Sanitize
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
$pin = Get-Content (Join-Path $PSScriptRoot 'ghostty-vt.json') -Raw | ConvertFrom-Json
$zigVersion = $pin.zig.version
$target = if ($Architecture -eq 'x64') { 'x86_64-windows-msvc' } else { 'aarch64-windows-msvc' }

New-Item -ItemType Directory -Force $BuildRoot | Out-Null
$BuildRoot = Resolve-Path $BuildRoot

# Zig runs on the build machine, which is x64 here regardless of the target architecture.
$zigDir = Join-Path $BuildRoot "zig-x86_64-windows-$zigVersion"
$zig = Join-Path $zigDir 'zig.exe'
if (-not (Test-Path $zig)) {
    $zip = Join-Path $BuildRoot 'zig.zip'
    Invoke-WebRequest "https://ziglang.org/download/$zigVersion/zig-x86_64-windows-$zigVersion.zip" -OutFile $zip
    $expected = $pin.zig.sha256.'x86_64-windows'
    if ((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() -ne $expected) {
        Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue
        throw 'Zig archive hash mismatch'
    }
    Expand-Archive $zip -DestinationPath $BuildRoot
    Remove-Item $zip
}

$sdkTarget = if ($Architecture -eq 'x64') { 'x86_64-windows-gnu' } else { 'aarch64-windows-gnu' }
$sdkName = "ghostty-vt-$($pin.ghostty.version)-$sdkTarget"
$zip = Join-Path $BuildRoot "$sdkName.zip"
$expected = $pin.ghostty.sha256.$sdkTarget
if (-not $expected) { throw "Missing Windows SDK hash for $sdkTarget" }
if (-not (Test-Path $zip)) {
    Invoke-WebRequest "https://release.files.ghostty.org/libghostty-vt/$($pin.ghostty.version)/$sdkName.zip" -OutFile $zip
}
if ((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() -ne $expected) {
    Remove-Item -LiteralPath $zip
    throw 'Ghostty Windows SDK archive hash mismatch; removed cached download'
}
# Extract the verified archive each time the shim is built, so headers and libraries match.
Expand-Archive $zip -DestinationPath $BuildRoot -Force
$prefix = Join-Path $BuildRoot $sdkName

$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $BuildRoot 'zig-global-cache'
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $BuildRoot 'zig-local-cache'

$out = if ($OutputDir) { $OutputDir } else { Join-Path $repo ".artifacts\ghostty-vt\$Architecture" }
New-Item -ItemType Directory -Force $out | Out-Null
$cflags = if ($Sanitize) {
    @('-g', '-O1', '-Wall', '-Wextra', '-Werror', '-Wno-unused-parameter', '-fsanitize=undefined', '-fsanitize-trap=undefined')
} else {
    @('-O2', '-Wall', '-Werror')
}
& $zig cc -shared @cflags -target $target -I (Join-Path $prefix 'include') `
    (Join-Path $repo 'src\Terminal\Native\Shim\reseshvt.c') (Join-Path $prefix 'lib\ghostty-vt.lib') -lkernel32 `
    -o (Join-Path $out 'reseshvt.dll')
if ($LASTEXITCODE -ne 0) { throw 'reseshvt build failed' }
Copy-Item (Join-Path $prefix 'bin\ghostty-vt.dll') $out -Force
Copy-Item (Join-Path $prefix 'LICENSE') (Join-Path $out 'LICENSE.ghostty.txt') -Force
Remove-Item (Join-Path $out '*.lib') -ErrorAction SilentlyContinue
Write-Host "libghostty-vt $($pin.ghostty.version) for $Architecture -> $out"

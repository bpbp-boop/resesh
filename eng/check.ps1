# Runs the full local verification pipeline matching CI: app build, all three .NET test suites,
# and all Node source guardrail checks. Pass -AotPublish to also run a local Native AOT publish
# smoke check.
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [ValidateSet("x64", "ARM64")]
    [string]$Platform = $(if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64") { "ARM64" } else { "x64" }),
    [switch]$SkipGhosttyVtBuild,
    [switch]$NoRestore,
    [switch]$SanitizeShim,
    [switch]$AotPublish,
    [switch]$SingleProc
)

$ErrorActionPreference = "Stop"
$repo = Resolve-Path (Join-Path $PSScriptRoot "..")
Push-Location $repo
try {
    $msbuildArgs = @()
    if ($SingleProc) {
        $msbuildArgs += "-m:1"
    }
    if ($SkipGhosttyVtBuild) {
        $msbuildArgs += "-p:SkipGhosttyVtBuild=true"
    }
    if ($NoRestore) {
        $msbuildArgs += "--no-restore"
    }

    function Invoke-Step {
        param(
            [string]$Name,
            [scriptblock]$Action
        )
        Write-Host "==> $Name" -ForegroundColor Cyan
        & $Action
        if ($LASTEXITCODE -ne 0) {
            throw "$Name failed with exit code $LASTEXITCODE."
        }
    }

    Invoke-Step "Build Resesh.App ($Configuration|$Platform)" {
        dotnet build src/App/Resesh.App.csproj --configuration $Configuration -p:Platform=$Platform @msbuildArgs
    }

    Invoke-Step "Test Core ($Configuration)" {
        dotnet test tests/Core.Tests/Resesh.Core.Tests.csproj --configuration $Configuration @msbuildArgs
    }

    Invoke-Step "Test AppLogic ($Configuration)" {
        dotnet test tests/AppLogic.Tests/Resesh.AppLogic.Tests.csproj --configuration $Configuration @msbuildArgs
    }

    Invoke-Step "Test Terminal ($Configuration|$Platform)" {
        dotnet test tests/Terminal.Tests/Resesh.Terminal.Tests.csproj --configuration $Configuration -p:Platform=$Platform @msbuildArgs
    }

    if ($SanitizeShim) {
        $arch = $Platform.ToLowerInvariant()
        $ubsanDir = Join-Path $repo ".artifacts\ghostty-vt-ubsan\$arch"
        Invoke-Step "Verify native shim under UBSan ($Configuration|$Platform)" {
            & (Join-Path $PSScriptRoot "build-ghostty-vt.ps1") -Architecture $arch -OutputDir $ubsanDir -Sanitize
            if ($LASTEXITCODE -ne 0) { return }
            $testGhostty = Join-Path $repo "tests\Terminal.Tests\bin\$Platform\$Configuration\net10.0\GhosttyVt"
            if (-not (Test-Path $testGhostty)) {
                $testGhostty = Join-Path $repo "tests\Terminal.Tests\bin\$Configuration\net10.0\GhosttyVt"
            }
            Copy-Item (Join-Path $ubsanDir "reseshvt.dll") (Join-Path $testGhostty "reseshvt.dll") -Force
            dotnet test tests/Terminal.Tests/Resesh.Terminal.Tests.csproj --configuration $Configuration -p:Platform=$Platform --no-build
        }
    }

    Invoke-Step "Run Node guardrail checks" {
        $guardrails = Get-ChildItem tests -Filter *.js -File | ForEach-Object FullName
        node --test @guardrails
    }

    if ($AotPublish) {
        $arch = $Platform.ToLowerInvariant()
        $runtime = "win-$arch"
        $publishDir = Join-Path $repo ".artifacts\local-aot-check\$arch"
        if (Test-Path $publishDir) {
            Remove-Item -LiteralPath $publishDir -Recurse -Force
        }
        Invoke-Step "Native AOT publish smoke check (Release|$Platform)" {
            dotnet publish src/App/Resesh.App.csproj `
                --configuration Release `
                --runtime $runtime `
                --self-contained true `
                -p:Platform=$Platform `
                -p:PublishDir="$publishDir/" `
                @msbuildArgs
        }
        $exe = Join-Path $publishDir "Resesh.App.exe"
        if (-not (Test-Path $exe -PathType Leaf)) {
            throw "Native AOT publish did not produce Resesh.App.exe."
        }
        foreach ($forbidden in @("Resesh.App.dll", "coreclr.dll")) {
            if (Test-Path (Join-Path $publishDir $forbidden)) {
                throw "Native AOT publish contains $forbidden; app was not compiled with Native AOT."
            }
        }
        foreach ($required in @("conpty.dll", "$arch\OpenConsole.exe")) {
            if (-not (Test-Path (Join-Path $publishDir $required) -PathType Leaf)) {
                throw "Native AOT publish is missing sideloaded ConPTY file $required."
            }
        }
        Write-Host "Native AOT publish verified: $exe" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}

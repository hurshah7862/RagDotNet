# For each version in versions.txt: writes the compatibility corpus with that RagDotNet version (eng/compat/Writer), then reads
# it with the current source (tests/RagDotNet.CompatTests).
# Usage: pwsh eng/compat/run.ps1 -Store sqlite -Packages artifacts/packages
#        pwsh eng/compat/run.ps1 -Store postgres -Connection "Host=...;Database=compat;..." -Packages artifacts/packages
# -Packages is needed only when versions.txt lists "local" (the packages the build just packed). For PostgreSQL and SQL Server
# the writer drops and creates the database the connection string names.
param(
    [Parameter(Mandatory)] [ValidateSet('sqlite', 'postgres', 'sqlserver')] [string] $Store,
    [string] $Connection,
    [string] $Packages,
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = (Resolve-Path (Join-Path $here '../..')).Path
if ($Store -ne 'sqlite' -and -not $Connection) { throw "-Connection is required for $Store." }

$versions = Get-Content (Join-Path $here 'versions.txt') | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') }
if ($versions.Count -eq 0) { throw 'versions.txt lists no versions.' }

$tests = Join-Path $root 'tests/RagDotNet.CompatTests'
dotnet build $tests --configuration $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$writer = Join-Path $here 'Writer/Writer.csproj'
$failed = @()
foreach ($version in $versions) {
    Write-Host "::group::RagDotNet $version on $Store"
    $nugetPackages = $env:NUGET_PACKAGES
    try {
        if ($version -eq 'local') {
            if (-not $Packages) { throw 'versions.txt lists "local": pass -Packages with the packed packages.' }
            $feed = Join-Path $here 'packages'
            Remove-Item -Recurse -Force $feed -ErrorAction SilentlyContinue
            New-Item -ItemType Directory -Force $feed | Out-Null
            Get-ChildItem (Resolve-Path $Packages) -Filter '*.nupkg' | Copy-Item -Destination $feed
            # A fresh package cache, so a cached package with the same version can never stand in for the one just packed.
            $env:NUGET_PACKAGES = Join-Path ([System.IO.Path]::GetTempPath()) "ragdotnet-compat-nuget-$([guid]::NewGuid().ToString('N'))"
            $config = Join-Path $here 'nuget.local.config'
            $pin = '*-*'
        }
        else {
            $config = Join-Path $here 'nuget.config'
            $pin = $version
        }

        dotnet restore $writer --configfile $config "-p:RagDotNetVersion=$pin"
        if ($LASTEXITCODE -ne 0) { throw "restore failed for $version" }

        $out = Join-Path $here "out/$version/$Store"
        $writerArgs = @($out, $Store)
        if ($Connection) { $writerArgs += $Connection }
        dotnet run --project $writer --no-restore --configuration $Configuration "-p:RagDotNetVersion=$pin" -- @writerArgs
        if ($LASTEXITCODE -ne 0) { throw "the writer failed for $version" }

        $env:RAGDOTNET_COMPAT_DIR = $out
        $env:RAGDOTNET_COMPAT_CONNECTION = $Connection
        # 11 tests (the search test runs twice); skipped tests do not count, so a missing corpus fails the run.
        dotnet test --project $tests --no-build --configuration $Configuration --minimum-expected-tests 11
        if ($LASTEXITCODE -ne 0) { throw "the current source could not read what $version wrote" }
    }
    catch {
        Write-Host "FAIL ${version}: $_"
        $failed += $version
    }
    finally {
        if ($version -eq 'local' -and $env:NUGET_PACKAGES -ne $nugetPackages) {
            Remove-Item -Recurse -Force $env:NUGET_PACKAGES -ErrorAction SilentlyContinue
        }
        $env:NUGET_PACKAGES = $nugetPackages
        Remove-Item Env:RAGDOTNET_COMPAT_DIR, Env:RAGDOTNET_COMPAT_CONNECTION -ErrorAction SilentlyContinue
        Write-Host '::endgroup::'
    }
}

if ($failed.Count -gt 0) {
    Write-Host "Stored data compatibility failed on $Store for: $($failed -join ', ')"
    exit 1
}
Write-Host "Stored data compatibility passed on $Store for: $($versions -join ', ')"

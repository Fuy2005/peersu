# Assembles a packaged Peersu! release into dist\peersu!\ :
#
#   peersu!.exe  — the launcher (single-file, framework-dependent; needs the .NET 10 runtime)
#   bin\         — the full game output (osu.Desktop Release build)
#   logs\        — empty; the game writes its logs here on first launch
#   version.txt  — release tag checked by the launcher against GitHub Releases
#
# Usage:  ./package-release.ps1 [-Version v1.0]   (requires the .NET 10 SDK on PATH)

param(
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'

try {

$repoRoot        = $PSScriptRoot
$gameProject     = Join-Path $repoRoot 'osu.Desktop\osu.Desktop.csproj'
$launcherProject = Join-Path $repoRoot 'Peersu.Launcher\Peersu.Launcher.csproj'
$gameOutput      = Join-Path $repoRoot 'osu.Desktop\bin\Release\net10.0'
$launcherPublish = Join-Path $repoRoot 'Peersu.Launcher\bin\Release\net10.0-windows\win-x64\publish'
$distRoot        = Join-Path $repoRoot 'dist'
$packageRoot     = Join-Path $distRoot 'peersu!'

Write-Host '== Building game (osu.Desktop, Release) =='
dotnet build $gameProject -c Release --nologo -v m -p:RestoreBuildInParallel=false -p:UseSharedCompilation=false -m:1
if ($LASTEXITCODE -ne 0) { throw "Game build failed (exit code $LASTEXITCODE)." }

# Realm's Fody weaver must have run for this Release build (see the
# EnsureRealmWeaving target in osu.Game.csproj). Without weaving, Realm schema
# discovery fails at runtime ("The class X is not in the limited set of classes
# for this realm"), so refuse to package an un-woven osu.Game.dll.
$fodyWeaveCache = Join-Path $repoRoot 'osu.Game\obj\Release\net10.0\osu.Game.csproj.Fody.CopyLocal.cache'
if (-not (Test-Path $fodyWeaveCache)) {
    throw "Realm Fody weaving cache missing for osu.Game Release - refusing to package an un-woven osu.Game.dll."
}

Write-Host '== Publishing launcher (single-file, win-x64) =='
dotnet publish $launcherProject -c Release -r win-x64 --nologo -v m -p:RestoreBuildInParallel=false -p:UseSharedCompilation=false -m:1
if ($LASTEXITCODE -ne 0) { throw "Launcher publish failed (exit code $LASTEXITCODE)." }

# Refuse to clobber a package that is currently running.
$running = Get-Process -Name 'osu!', 'peersu!' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($packageRoot, [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    throw "A packaged Peersu! instance is running from '$packageRoot' - close it before packaging."
}

Write-Host '== Assembling dist\peersu! =='
if (Test-Path $packageRoot) { Remove-Item $packageRoot -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $packageRoot 'bin') | Out-Null
New-Item -ItemType Directory -Path (Join-Path $packageRoot 'logs') | Out-Null

# Game binaries. This release launches as Windows x64 and only needs that RID's
# native runtime assets.
Copy-Item (Join-Path $gameOutput '*') (Join-Path $packageRoot 'bin') -Recurse -Force
Remove-Item (Join-Path $packageRoot 'bin\linux-x64') -Recurse -Force -ErrorAction SilentlyContinue
$runtimeRoot = Join-Path $packageRoot 'bin\runtimes'
if (Test-Path -LiteralPath $runtimeRoot) {
    Get-ChildItem -LiteralPath $runtimeRoot -Directory |
        Where-Object { $_.Name -ne 'win-x64' } |
        Remove-Item -Recurse -Force
}

# Launcher: only the single-file exe (skip debug symbols and generated docs).
Copy-Item (Join-Path $launcherPublish 'peersu!.exe') $packageRoot -Force

# Version tag read by the launcher when checking GitHub Releases for updates.
if ([string]::IsNullOrWhiteSpace($Version)) {
    $prevErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $gitTag = git -C $repoRoot describe --tags --abbrev=0 2>$null
    $gitExit = $LASTEXITCODE
    $ErrorActionPreference = $prevErrorAction

    if ($gitExit -eq 0 -and -not [string]::IsNullOrWhiteSpace($gitTag)) {
        $Version = $gitTag.Trim()
    } else {
        $Version = 'v1.0'
    }
}
Set-Content -Path (Join-Path $packageRoot 'version.txt') -Value $Version -NoNewline -Encoding UTF8

Write-Host ''
Write-Host "Packaged release ready: $packageRoot ($Version)"
Get-ChildItem $packageRoot | Select-Object Name, Length
} catch {
    Write-Host ''
    Write-Host "ERROR: $_" -ForegroundColor Red
    exit 1
} finally {
    Read-Host 'Press Enter to exit'
}

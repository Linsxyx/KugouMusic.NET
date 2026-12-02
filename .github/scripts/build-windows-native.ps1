[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Rid
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Building Windows taskbar native components requires Windows.'
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$outputNativeDir = Join-Path $repoRoot 'src\Apps\KugouAvaloniaPlayer\Native'
New-Item -ItemType Directory -Path $outputNativeDir -Force | Out-Null

$targetConfig = switch ($Rid) {
    'win-x64' {
        @{
            RustTarget        = 'x86_64-pc-windows-msvc'
            CmakeArch         = 'x64'
            ExpectedPeMachine = [uint16]0x8664
            ArchLabel         = 'AMD64 (x64)'
        }
    }
    'win-arm64' {
        @{
            RustTarget        = 'aarch64-pc-windows-msvc'
            CmakeArch         = 'ARM64'
            ExpectedPeMachine = [uint16]0xAA64
            ArchLabel         = 'ARM64'
        }
    }
}

function Assert-PeMachine {
    param(
        [Parameter(Mandatory = $true)] [string] $FilePath,
        [Parameter(Mandatory = $true)] [uint16] $ExpectedMachine,
        [Parameter(Mandatory = $true)] [string] $ExpectedLabel
    )

    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) {
        throw "Expected native binary was not produced: $FilePath"
    }

    $bytes = [IO.File]::ReadAllBytes($FilePath)
    if ($bytes.Length -lt 64 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "File is not a valid PE binary (missing MZ header): $FilePath"
    }

    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 6) -gt $bytes.Length) {
        throw "Invalid PE header offset ($peOffset) in: $FilePath"
    }

    if ($bytes[$peOffset] -ne 0x50 -or $bytes[$peOffset + 1] -ne 0x45 -or $bytes[$peOffset + 2] -ne 0 -or $bytes[$peOffset + 3] -ne 0) {
        throw "Invalid PE signature in: $FilePath"
    }

    $actualMachine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    if ($actualMachine -ne $ExpectedMachine) {
        throw ("PE architecture mismatch for {0}: expected 0x{1:X4} ({2}), got 0x{3:X4}" -f $FilePath, $ExpectedMachine, $ExpectedLabel, $actualMachine)
    }

    Write-Host ("Verified PE {0} ({1}): {2}" -f ("0x{0:X4}" -f $actualMachine), $ExpectedLabel, $FilePath)
}

# 1. Build KugouTaskbarNative.dll (Rust)
$rustProjectDir = Join-Path $repoRoot 'src\Native\KugouTaskbarNative'
$rustManifest = Join-Path $rustProjectDir 'Cargo.toml'
Write-Host "Building KugouTaskbarNative.dll for $($targetConfig.RustTarget)..."
& cargo build --locked --release --target $targetConfig.RustTarget --manifest-path $rustManifest
if ($LASTEXITCODE -ne 0) {
    throw "cargo build failed for KugouTaskbarNative ($($targetConfig.RustTarget)) with exit code $LASTEXITCODE"
}

$builtDll = Join-Path $rustProjectDir "target\$($targetConfig.RustTarget)\release\KugouTaskbarNative.dll"
$destDll = Join-Path $outputNativeDir 'KugouTaskbarNative.dll'
Copy-Item -LiteralPath $builtDll -Destination $destDll -Force
Assert-PeMachine -FilePath $destDll -ExpectedMachine $targetConfig.ExpectedPeMachine -ExpectedLabel $targetConfig.ArchLabel

# 2. Build KugouTaskbarLyrics.exe (C++20 Modules via CMake)
$cppProjectDir = Join-Path $repoRoot 'src\Native\KugouTaskbarLyricsNative'
$cppBuildDir = Join-Path $cppProjectDir "build-$Rid"
if (Test-Path -LiteralPath $cppBuildDir) {
    Remove-Item -LiteralPath $cppBuildDir -Recurse -Force
}

$ninjaCmd = Get-Command ninja -ErrorAction SilentlyContinue
if ($null -ne $ninjaCmd) {
    Write-Host "Building KugouTaskbarLyrics.exe ($Rid) with CMake + Ninja..."
    & cmake -S $cppProjectDir -B $cppBuildDir -G Ninja -DCMAKE_BUILD_TYPE=Release
    if ($LASTEXITCODE -ne 0) {
        throw "CMake configure (Ninja) failed for KugouTaskbarLyricsNative ($Rid) with exit code $LASTEXITCODE"
    }

    & cmake --build $cppBuildDir
    if ($LASTEXITCODE -ne 0) {
        throw "CMake build (Ninja) failed for KugouTaskbarLyricsNative ($Rid) with exit code $LASTEXITCODE"
    }

    $builtExe = Join-Path $cppBuildDir 'KugouTaskbarLyricsNative.exe'
}
else {
    Write-Host "Ninja not found; building KugouTaskbarLyrics.exe ($Rid) with Visual Studio generator (-A $($targetConfig.CmakeArch))..."
    & cmake -S $cppProjectDir -B $cppBuildDir -A $targetConfig.CmakeArch
    if ($LASTEXITCODE -ne 0) {
        throw "CMake configure (Visual Studio) failed for KugouTaskbarLyricsNative ($Rid) with exit code $LASTEXITCODE"
    }

    & cmake --build $cppBuildDir --config Release
    if ($LASTEXITCODE -ne 0) {
        throw "CMake build (Visual Studio) failed for KugouTaskbarLyricsNative ($Rid) with exit code $LASTEXITCODE"
    }

    $builtExe = Join-Path $cppBuildDir 'Release\KugouTaskbarLyricsNative.exe'
}

$destExe = Join-Path $outputNativeDir 'KugouTaskbarLyrics.exe'
Copy-Item -LiteralPath $builtExe -Destination $destExe -Force
Assert-PeMachine -FilePath $destExe -ExpectedMachine $targetConfig.ExpectedPeMachine -ExpectedLabel $targetConfig.ArchLabel

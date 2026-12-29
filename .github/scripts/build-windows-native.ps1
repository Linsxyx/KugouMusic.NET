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

function Assert-NoVcRuntimeImports {
    param(
        [Parameter(Mandatory = $true)] [string] $FilePath
    )

    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) {
        throw "Expected native binary was not produced: $FilePath"
    }

    $bytes = [IO.File]::ReadAllBytes($FilePath)
    if ($bytes.Length -lt 64 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "File is not a valid PE binary (missing MZ header): $FilePath"
    }

    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 24) -gt $bytes.Length) {
        throw "Invalid PE header offset ($peOffset) in: $FilePath"
    }

    $numberOfSections = [BitConverter]::ToUInt16($bytes, $peOffset + 6)
    $sizeOfOptionalHeader = [BitConverter]::ToUInt16($bytes, $peOffset + 20)
    $optOffset = $peOffset + 24
    if (($optOffset + $sizeOfOptionalHeader) -gt $bytes.Length) {
        throw "Invalid PE optional header bounds in: $FilePath"
    }

    $magic = [BitConverter]::ToUInt16($bytes, $optOffset)
    $dataDirOffset = switch ($magic) {
        0x20B { $optOffset + 112 } # PE32+
        0x10B { $optOffset + 96 }  # PE32
        default { throw ("Unsupported PE optional header magic 0x{0:X4} in: {1}" -f $magic, $FilePath) }
    }
    $optEndOffset = $optOffset + $sizeOfOptionalHeader
    if ($dataDirOffset -gt $optEndOffset) {
        throw "Truncated PE data directory header in: $FilePath"
    }
    $numberOfRvaAndSizes = [BitConverter]::ToUInt32($bytes, $dataDirOffset - 4)
    $importDirRva = if ($numberOfRvaAndSizes -gt 1 -and ($dataDirOffset + 16) -le $optEndOffset) { [BitConverter]::ToUInt32($bytes, $dataDirOffset + 8) } else { [uint32]0 }
    $delayDirRva = if ($numberOfRvaAndSizes -gt 13 -and ($dataDirOffset + 14 * 8) -le $optEndOffset) { [BitConverter]::ToUInt32($bytes, $dataDirOffset + 13 * 8) } else { [uint32]0 }

    $sections = [System.Collections.Generic.List[object]]::new()
    $secOffset = $optEndOffset
    for ($i = 0; $i -lt $numberOfSections; $i++) {
        $entryOffset = $secOffset + ($i * 40)
        if (($entryOffset + 40) -gt $bytes.Length) {
            throw "Truncated PE section table in: $FilePath"
        }

        $virtualAddress = [BitConverter]::ToUInt32($bytes, $entryOffset + 12)
        $sizeOfRawData = [BitConverter]::ToUInt32($bytes, $entryOffset + 16)
        $pointerToRawData = [BitConverter]::ToUInt32($bytes, $entryOffset + 20)
        $sections.Add([pscustomobject]@{
            VirtualAddress   = [uint64]$virtualAddress
            SizeOfRawData    = [uint64]$sizeOfRawData
            PointerToRawData = [uint64]$pointerToRawData
        })
    }

    $resolveRva = {
        param([uint32] $rva)
        $rva64 = [uint64]$rva
        foreach ($sec in $sections) {
            if ($sec.SizeOfRawData -gt 0 -and $rva64 -ge $sec.VirtualAddress -and $rva64 -lt ($sec.VirtualAddress + $sec.SizeOfRawData)) {
                $rawOffset = $sec.PointerToRawData + ($rva64 - $sec.VirtualAddress)
                if ($rawOffset -lt [uint64]$bytes.Length) {
                    return [int]$rawOffset
                }
            }
        }
        return -1
    }

    $readAsciiZ = {
        param([int] $offset)
        if ($offset -lt 0 -or $offset -ge $bytes.Length) {
            return ''
        }
        $end = $offset
        while ($end -lt $bytes.Length -and $bytes[$end] -ne 0) {
            $end++
        }
        return [Text.Encoding]::ASCII.GetString($bytes, $offset, $end - $offset)
    }

    $importedDlls = [System.Collections.Generic.List[string]]::new()

    if ($importDirRva -ne 0) {
        $descOff = & $resolveRva $importDirRva
        if ($descOff -lt 0) {
            throw "Failed to resolve PE import directory RVA in: $FilePath"
        }
        while (($descOff + 20) -le $bytes.Length) {
            $origFirstThunk = [BitConverter]::ToUInt32($bytes, $descOff)
            $nameRva = [BitConverter]::ToUInt32($bytes, $descOff + 12)
            $firstThunk = [BitConverter]::ToUInt32($bytes, $descOff + 16)
            if ($origFirstThunk -eq 0 -and $nameRva -eq 0 -and $firstThunk -eq 0) {
                break
            }
            if ($nameRva -ne 0) {
                $nameOff = & $resolveRva $nameRva
                $dllName = & $readAsciiZ $nameOff
                if (-not [string]::IsNullOrWhiteSpace($dllName)) {
                    $importedDlls.Add($dllName)
                }
            }
            $descOff += 20
        }
    }

    if ($delayDirRva -ne 0) {
        $descOff = & $resolveRva $delayDirRva
        if ($descOff -ge 0) {
            while (($descOff + 32) -le $bytes.Length) {
                $attrs = [BitConverter]::ToUInt32($bytes, $descOff)
                $nameRva = [BitConverter]::ToUInt32($bytes, $descOff + 4)
                if ($nameRva -eq 0) {
                    break
                }
                if (($attrs -band 1) -ne 0) {
                    $nameOff = & $resolveRva $nameRva
                    $dllName = & $readAsciiZ $nameOff
                    if (-not [string]::IsNullOrWhiteSpace($dllName)) {
                        $importedDlls.Add($dllName)
                    }
                }
                $descOff += 32
            }
        }
    }

    if ($importedDlls.Count -eq 0) {
        throw "No PE import descriptors found in: $FilePath"
    }

    $forbiddenPattern = '^(vcruntime\d|msvcp\d|concrt\d|vccorlib\d|mfc\d|ucrtbased).*\.dll$'
    $forbidden = @($importedDlls | Where-Object { $_ -imatch $forbiddenPattern } | Sort-Object -Unique)
    if ($forbidden.Count -gt 0) {
        throw ("Forbidden VC++ runtime DLL dependency detected in {0}: {1}" -f $FilePath, ($forbidden -join ', '))
    }

    Write-Host ("Verified PE imports (no VC++ runtime dependency): {0} -> [{1}]" -f $FilePath, (@($importedDlls | Sort-Object -Unique) -join ', '))
}

# 1. Build KugouTaskbarNative.dll (Rust)
$rustProjectDir = Join-Path $repoRoot 'src\Native\KugouTaskbarNative'
Write-Host "Building KugouTaskbarNative.dll for $($targetConfig.RustTarget)..."
Push-Location -LiteralPath $rustProjectDir
try {
    # Run inside the crate directory so Cargo discovers .cargo/config.toml (+crt-static).
    & cargo build --locked --release --target $targetConfig.RustTarget
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build failed for KugouTaskbarNative ($($targetConfig.RustTarget)) with exit code $LASTEXITCODE"
    }
}
finally {
    Pop-Location
}

$builtDll = Join-Path $rustProjectDir "target\$($targetConfig.RustTarget)\release\KugouTaskbarNative.dll"
$destDll = Join-Path $outputNativeDir 'KugouTaskbarNative.dll'
Copy-Item -LiteralPath $builtDll -Destination $destDll -Force
Assert-PeMachine -FilePath $destDll -ExpectedMachine $targetConfig.ExpectedPeMachine -ExpectedLabel $targetConfig.ArchLabel
Assert-NoVcRuntimeImports -FilePath $destDll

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
Assert-NoVcRuntimeImports -FilePath $destExe

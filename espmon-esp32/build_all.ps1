# build_all.ps1 - Build all ESP monitor board configurations in parallel

param(
    [int]$MaxParallel = [Environment]::ProcessorCount
)

$ErrorActionPreference = "Stop"

# Check for IDF_PATH
if (-not $env:IDF_TOOLS_PATH) {
    Write-Host "ERROR: IDF_PATH environment variable not set!" -ForegroundColor Red
    Write-Host "Please install ESP-IDF and run the installer's environment setup."
    exit 1
}

Write-Host "Activating ESP-IDF environment..." -ForegroundColor Cyan

$espIdfConfigPath = Join-Path $env:IDF_TOOLS_PATH "esp_idf.json"
if (-not (Test-Path $espIdfConfigPath)) {
    Write-Host "ERROR: esp_idf.json not found at $espIdfConfigPath" -ForegroundColor Red
    exit 1
}

$espIdfConfig = Get-Content $espIdfConfigPath | ConvertFrom-Json
$idfId = $espIdfConfig.idfSelectedId
$initScript = Join-Path $env:IDF_TOOLS_PATH "Initialize-Idf.ps1"

Write-Host "Using ESP-IDF ID: $idfId" -ForegroundColor Gray

. $initScript -IdfId $idfId

if (-not (Get-Command idf.py -ErrorAction SilentlyContinue)) {
    Write-Host "Failed to activate ESP-IDF environment!" -ForegroundColor Red
    exit 1
}
$commonPath = Join-Path $PSScriptRoot ".."
$commonPath = Join-Path $commonPath "common"

$buffersPath = Join-Path $PSScriptRoot "htcw_buffers"

$buffersGenPath = Join-Path $buffersPath "buffers_gen_c.py"
$interfacePath = Join-Path $commonPath "interface.h"
$buffersTargetPath = Join-Path $PSScriptRoot "shared"
$buffersTargetPath = Join-Path $buffersTargetPath "main"

#./nanopb_generator/nanopb_generator.py -I ../common espmon.proto -D ../common
Write-Host "Generating htcw_buffers code" -ForegroundColor Gray
& python.exe $buffersGenPath --buffers --out $buffersTargetPath $interfacePath

# Read boards.json
$boardsJsonPath = Join-Path $PSScriptRoot "boards.json"
if (-not (Test-Path $boardsJsonPath)) {
    Write-Host "ERROR: boards.json not found at $boardsJsonPath" -ForegroundColor Red
    exit 1
}

$boardsData = Get-Content $boardsJsonPath | ConvertFrom-Json
$boards = $boardsData.boards

# Capture UTC epoch timestamp once for the whole build.
# This is passed to each firmware build as BUILD_TIMESTAMP_UTC so the
# firmware can report an exact UTC epoch value without any date/time parsing.
$buildTimestampUtc = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
Write-Host "Build timestamp (UTC): $buildTimestampUtc" -ForegroundColor Gray

Write-Host ""
Write-Host "========================================"
Write-Host "Building $($boards.Count) board configurations in parallel"
Write-Host "Max parallel jobs: $MaxParallel"
Write-Host "========================================"
Write-Host ""

# Create firmware output directory: <repo>\firmware. It ends up holding
# boards.zip, boards.json and FirmwareBuildTimestamp.cs, which Espmon.Service
# embeds/compiles to do its flashing.
$firmwareDir = Join-Path $PSScriptRoot ".."
$firmwareDir = Join-Path $firmwareDir "firmware"
$firmwareDir = [System.IO.Path]::GetFullPath($firmwareDir)

if (-not (Test-Path $firmwareDir)) {
    New-Item -ItemType Directory -Path $firmwareDir | Out-Null
}

# Runs a native command without $ErrorActionPreference = "Stop" turning its
# stderr output into a terminating error. Returns output and exit code.
function Invoke-Native([scriptblock]$Command) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = & $Command 2>&1 | Out-String
        return @{ Output = $output; ExitCode = $LASTEXITCODE }
    }
    finally {
        $ErrorActionPreference = $previous
    }
}

function Remove-BoardPath([string]$Name, [string]$Path) {
    if (Test-Path $Path) {
        Write-Host "  [$Name] Removing $Path" -ForegroundColor DarkYellow
        Remove-Item $Path -Recurse -Force
    }
}

function Get-BuildArgs([string]$Target, $Defines) {
    return @("-DIDF_TARGET=$Target", "-DBUILD_TIMESTAMP_UTC=$buildTimestampUtc") + (@($Defines) | Where-Object { $_ } | ForEach-Object {
        if ($_ -match '=') { "-D$_" } else { "-D$_=1" }
    })
}

# Gets a board ready to compile: cleans up anything a previous failed run left
# behind and downloads its managed components. This runs for one board at a
# time. The boards share ESP-IDF's component cache, and when several of them
# fetch the same component at once, one can get a half-copied component
# ("Directory '...managed_components/...' does not contain a component").
# Returns $null on success, otherwise an error message.
function Initialize-Board([string]$Name, [string]$Slug, [string]$Target, $Defines) {
    $boardDir = Join-Path (Join-Path $PSScriptRoot "boards") $Slug
    $buildDir = Join-Path $boardDir "build"
    $cmakeCache = Join-Path $buildDir "CMakeCache.txt"
    $sdkconfig = Join-Path $boardDir "sdkconfig"
    $managedDir = Join-Path $boardDir "managed_components"

    # "idf.py set-target" is deliberately not used. It always runs fullclean
    # first, which fails on a fresh board (nothing to clean) and leaves a build
    # folder without a CMakeCache.txt. idf.py then refuses to touch that folder
    # on every later run until it's deleted by hand. Instead the target is
    # passed at configure time with -DIDF_TARGET, and the cleaning is done here.

    # A build folder without CMakeCache.txt is debris from a failed configure.
    if ((Test-Path $buildDir) -and -not (Test-Path $cmakeCache)) {
        Write-Host "  [$Name] Build folder is incomplete (no CMakeCache.txt)." -ForegroundColor DarkYellow
        Remove-BoardPath $Name $buildDir
    }

    # Configured for a different chip: start over. sdkconfig is regenerated
    # from sdkconfig.defaults (itself generated from boards.json).
    $configured = $null
    if (Test-Path $cmakeCache) {
        $m = Select-String -Path $cmakeCache -Pattern '^IDF_TARGET:STRING=(.+)$' | Select-Object -First 1
        if ($m) { $configured = $m.Matches[0].Groups[1].Value.Trim() }
    }
    $sdkTarget = $null
    if (Test-Path $sdkconfig) {
        $m = Select-String -Path $sdkconfig -Pattern '^CONFIG_IDF_TARGET="(.+)"' | Select-Object -First 1
        if ($m) { $sdkTarget = $m.Matches[0].Groups[1].Value.Trim() }
    }
    if (($configured -and $configured -ne $Target) -or ($sdkTarget -and $sdkTarget -ne $Target)) {
        Write-Host "  [$Name] Target changing to $Target; cleaning..." -ForegroundColor Yellow
        Remove-BoardPath $Name $buildDir
        Remove-BoardPath $Name $sdkconfig
    }

    # A component folder without a CMakeLists.txt was only partly copied.
    if (Test-Path $managedDir) {
        $broken = @(Get-ChildItem $managedDir -Directory | Where-Object { -not (Test-Path (Join-Path $_.FullName "CMakeLists.txt")) })
        if ($broken.Count -gt 0) {
            Write-Host "  [$Name] Incomplete components: $(($broken | ForEach-Object Name) -join ', ')" -ForegroundColor DarkYellow
            Remove-BoardPath $Name $managedDir
        }
    }

    if ((Test-Path $cmakeCache) -and (Test-Path $managedDir)) {
        Write-Host "  [$Name] Configured for $Target" -ForegroundColor DarkGray
        return $null
    }

    $dArgs = Get-BuildArgs $Target $Defines
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        Write-Host "  [$Name] Configuring and fetching components..." -ForegroundColor Yellow
        $r = Invoke-Native { idf.py -C $boardDir reconfigure @dArgs }
        if ($r.ExitCode -eq 0) { return $null }
        # Start the next attempt (or run) from a clean slate.
        if (-not (Test-Path $cmakeCache)) { Remove-BoardPath $Name $buildDir }
        Remove-BoardPath $Name $managedDir
        if ($attempt -eq 1) { Write-Host "  [$Name] Configure failed; retrying once..." -ForegroundColor DarkYellow }
    }
    return "Configure failed: $($r.Output)"
}

# Writes a generated file, but only if its content changed. Written as UTF-8
# without a BOM and with LF line endings. Returns $true if the file was written.
function Write-GeneratedFile([string]$BoardName, [string]$Path, [string[]]$Lines) {
    $text = ($Lines -join "`n") + "`n"
    if (Test-Path $Path) {
        # ReadAllText drops a BOM; older runs wrote CRLF and a BOM, which isn't a change
        $existing = [System.IO.File]::ReadAllText($Path).Replace("`r`n", "`n")
        if ($existing -ceq $text) { return $false }
    }
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [System.IO.File]::WriteAllText($Path, $text, [System.Text.UTF8Encoding]::new($false))
    Write-Host "  [$BoardName] Written: $(Split-Path -Leaf $Path)" -ForegroundColor Gray
    return $true
}

# Builds a board's sdkconfig.defaults from boards.json. Settings are merged in
# this order, later ones winning:
#   1. the root "sdkconfig" object: settings for every board
#   2. each preset the board names in "sdkconfig_presets", in order; presets are
#      defined in the root "sdkconfig_presets" object (e.g. a PSRAM setup)
#   3. the board's own "sdkconfig" object
# Setting a value to null drops it, leaving that setting at ESP-IDF's default.
# Values: true/false -> y/n, numbers as-is, strings quoted.
function Get-SdkconfigDefaults($BoardsData, $Board, [string]$BoardName) {
    $sources = [System.Collections.Generic.List[object]]::new()
    $sources.Add($BoardsData.sdkconfig)
    foreach ($presetName in @($Board.sdkconfig_presets)) {
        if ($null -eq $presetName) { continue }
        $preset = $null
        if ($BoardsData.sdkconfig_presets) {
            $preset = $BoardsData.sdkconfig_presets.PSObject.Properties[$presetName]
        }
        if ($null -eq $preset) {
            throw "boards.json: $BoardName uses sdkconfig preset `"$presetName`", which isn't defined in the root `"sdkconfig_presets`""
        }
        $sources.Add($preset.Value)
    }
    $sources.Add($Board.sdkconfig)

    $merged = [ordered]@{}
    foreach ($source in $sources) {
        if ($null -eq $source) { continue }
        foreach ($prop in $source.PSObject.Properties) {
            if ($prop.Name -cnotmatch '^CONFIG_[A-Z0-9_]+$') {
                throw "boards.json: `"$($prop.Name)`" in an sdkconfig object (for $BoardName) is not a CONFIG_ name"
            }
            $merged[$prop.Name] = $prop.Value
        }
    }
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("# Auto-generated by build_all.ps1 from boards.json -- do not edit by hand.")
    foreach ($name in $merged.Keys) {
        $value = $merged[$name]
        if ($null -eq $value) { continue }
        if ($value -is [bool]) {
            $text = if ($value) { "y" } else { "n" }
        }
        elseif ($value -is [string]) {
            $text = '"' + $value.Replace('\', '\\').Replace('"', '\"') + '"'
        }
        elseif ($value -is [int] -or $value -is [long] -or $value -is [decimal] -or $value -is [double]) {
            $text = [System.Convert]::ToString($value, [System.Globalization.CultureInfo]::InvariantCulture)
        }
        else {
            throw "boards.json: $name (for $BoardName) must be true, false, a number, a string or null"
        }
        $lines.Add("$name=$text")
    }
    return $lines
}

# boards\<slug>\main\CMakeLists.txt, the same for every board.
$mainCMakeLines = @(
    'set(SHARED_MAIN_DIR "${CMAKE_CURRENT_LIST_DIR}/../../../shared/main")'
    'set(COMMON_DIR "${CMAKE_CURRENT_LIST_DIR}/../../../../common")'
    ''
    'file(GLOB_RECURSE SHARED_SOURCES "${SHARED_MAIN_DIR}/*.cpp" "${SHARED_MAIN_DIR}/*.c")'
    ''
    'idf_component_register('
    '    SRCS ${SHARED_SOURCES}'
    '    INCLUDE_DIRS'
    '        "${SHARED_MAIN_DIR}"'
    '        "${COMMON_DIR}"'
    '        "${CMAKE_CURRENT_LIST_DIR}"'
    '    REQUIRES'
    '        freertos'
    '        esp_driver_uart'
    '        htcw_esp_panel'
    '        htcw_uix'
    '        esp_mm'
    ')'
)

$jobs = @()
$prepareFailures = @()
$pendingBuilds = @()
$scriptRootForJobs = $PSScriptRoot  # Capture it first

foreach ($board in $boards) {
    Write-Host "Preparing: $($board.name)" -ForegroundColor Cyan

    $boardName = $board.name
    $boardSlug = $board.slug
    $boardTarget = $board.target
    $boardId = $board.id
    $boardDiagonalInches = $board.diagonal_inches
    
    $boardDir = Join-Path (Join-Path $PSScriptRoot "boards") $boardSlug
    $mainDir = Join-Path $boardDir "main"

    # Everything under boards\<slug> is generated from boards.json. Each file is
    # only rewritten when its content changes, so editing one board in
    # boards.json doesn't force every board to be cleaned and rebuilt.
    $needsClean = $false
    $sdkconfigChanged = $false

    # main\idf_component.yml: global and board-specific dependencies
    $ymlLines = [System.Collections.Generic.List[string]]::new()
    $ymlLines.Add("## IDF Component Manager Manifest File")
    $ymlLines.Add("## Auto-generated by build_all.ps1 -- do not edit by hand.")
    $ymlLines.Add("dependencies:")
    $ymlLines.Add("  idf:")
    $ymlLines.Add("    version: '>=5.5.5'")
    $allDeps = @()
    if ($boardsData.dependencies) { $allDeps += $boardsData.dependencies }
    if ($board.dependencies)      { $allDeps += $board.dependencies }
    foreach ($dep in $allDeps) {
        $ymlLines.Add("  $($dep.id): `"$($dep.version)`"")
    }
    if (Write-GeneratedFile $boardName (Join-Path $mainDir "idf_component.yml") $ymlLines) { $needsClean = $true }

    # main\board_config.h
    # Escape inner quotes in display name for use in a C string literal
    $escapedName = $boardName -replace '"', '\"'
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("// <auto-generated>")
    $lines.Add("//   Generated by build_all.ps1 -- do not edit by hand.")
    $lines.Add("// </auto-generated>")
    $lines.Add("#ifndef BOARD_CONFIG_H")
    $lines.Add("#define BOARD_CONFIG_H")
    $lines.Add("#define FIRMWARE_BOARD_ID $boardId")
    $lines.Add("#define FIRMWARE_DISPLAY_NAME `"$escapedName`"")
    $lines.Add("#define FIRMWARE_SLUG `"$boardSlug`"")
    $lines.Add("#define LCD_INCHES ((float)${boardDiagonalInches})")
    $lines.Add("#endif")
    $null = Write-GeneratedFile $boardName (Join-Path $mainDir "board_config.h") $lines

    # main\CMakeLists.txt: the same for every board; the firmware sources live in shared\main
    $null = Write-GeneratedFile $boardName (Join-Path $mainDir "CMakeLists.txt") $mainCMakeLines

    # CMakeLists.txt (project)
    $cmakeLines = [System.Collections.Generic.List[string]]::new()
    $cmakeLines.Add("cmake_minimum_required(VERSION 3.16)")
    $cmakeLines.Add("")
    $cmakeLines.Add("# Auto-generated by build_all.ps1 -- do not edit by hand.")
    $cmakeLines.Add("")
    $cmakeLines.Add("# Injected by build system")
    $cmakeLines.Add("add_compile_definitions(BUILD_TIMESTAMP_UTC=`${BUILD_TIMESTAMP_UTC})")
    $cmakeLines.Add("")
    $cmakeLines.Add("# Board-specific defines")
    foreach ($define in $board.defines) {
        $cmakeLines.Add("add_compile_definitions($define)")
    }
    $cmakeLines.Add("")
    $cmakeLines.Add("include(`$ENV{IDF_PATH}/tools/cmake/project.cmake)")
    $cmakeLines.Add("")
    $cmakeLines.Add("project(espmon)")
    if (Write-GeneratedFile $boardName (Join-Path $boardDir "CMakeLists.txt") $cmakeLines) { $needsClean = $true }

    # sdkconfig.defaults: common settings, then the board's presets, then its own settings
    if (Write-GeneratedFile $boardName (Join-Path $boardDir "sdkconfig.defaults") (Get-SdkconfigDefaults $boardsData $board $boardName)) {
        $sdkconfigChanged = $true
    }

    # If any generated files changed, wipe build artifacts so CMake/IDF starts fresh
    if ($needsClean) {
        Remove-BoardPath $boardName (Join-Path $boardDir "build")
        Remove-BoardPath $boardName (Join-Path $boardDir "managed_components")
    }
    # ESP-IDF only applies sdkconfig.defaults to settings the board's sdkconfig
    # doesn't already have, so a changed defaults file means starting a new sdkconfig.
    if ($sdkconfigChanged) {
        Remove-BoardPath $boardName (Join-Path $boardDir "sdkconfig")
        Remove-BoardPath $boardName (Join-Path $boardDir "build")
    }

    $failure = Initialize-Board $boardName $boardSlug $boardTarget $board.defines
    if ($failure) {
        Write-Host "  [$boardName] $failure" -ForegroundColor Red
        $prepareFailures += @{ Name = $boardName; Slug = $boardSlug; Success = $false; Error = $failure }
        continue
    }
    $pendingBuilds += @{ Name = $boardName; Slug = $boardSlug; Target = $boardTarget; Defines = $board.defines }
}

# Compile in parallel. Nothing is downloaded at this point.
foreach ($pending in $pendingBuilds) {
    # Wait if we have hit max parallel jobs
    while ((Get-Job -State Running).Count -ge $MaxParallel) {
        Start-Sleep -Milliseconds 100
    }
    Write-Host "Starting build for: $($pending.Name)" -ForegroundColor Cyan
    $job = Start-Job -ScriptBlock {
        param($name, $slug, $target, $root, $buildTimestampUtc, $defines)

        $boardDir = "$root\boards\$slug"
        $buildDir = "$boardDir\build"

        $result = @{
            Name    = $name
            Slug    = $slug
            Success = $false
            Error   = $null
        }
            Write-Host "Name: $name" -ForegroundColor Cyan
            Write-Host "Slug: $slug" -ForegroundColor Cyan
            Write-Host "Target: $target" -ForegroundColor Cyan
            Write-Host ""
        $cmakeCache = "$buildDir\CMakeCache.txt"

        try {
            # Components were fetched and the target configured, one board at a
            # time, by Initialize-Board. Here we only compile.
            Write-Host "[$name] Building for $target..." -ForegroundColor Yellow
            $dArgs = @("-DIDF_TARGET=$target", "-DBUILD_TIMESTAMP_UTC=$buildTimestampUtc") + (@($defines) | Where-Object { $_ } | ForEach-Object {
                if ($_ -match '=') { "-D$_" } else { "-D$_=1" }
            })
            $buildOutput = & idf.py -C $boardDir build @dArgs 2>&1 | Out-String
            $buildExitCode = $LASTEXITCODE
            if ($buildExitCode -ne 0) {
                # If configure itself failed, don't leave a folder that would
                # make the next run fail too.
                if (-not (Test-Path $cmakeCache) -and (Test-Path $buildDir)) { Remove-Item $buildDir -Recurse -Force }
                # idf.py only prints the tail of ninja's progress; the actual
                # compiler errors are in build\log\idf_py_stderr_output_*.
                $details = ""
                $m = [regex]::Match($buildOutput, '(\S*idf_py_stderr_output_\d+)')
                if ($m.Success -and (Test-Path $m.Groups[1].Value)) {
                    $errLines = Get-Content $m.Groups[1].Value
                    $failedAt = ($errLines | Select-String -Pattern 'FAILED:|error:|Error ' | Select-Object -First 1)
                    $start = if ($failedAt) { [Math]::Max(0, $failedAt.LineNumber - 3) } else { [Math]::Max(0, $errLines.Count - 40) }
                    $details = "`n--- $($m.Groups[1].Value) ---`n" + (($errLines | Select-Object -Skip $start -First 60) -join "`n")
                }
                throw "Build failed with exit code $buildExitCode : $buildOutput$details"
            }

            Write-Host "[$name] Build completed, creating output directory..." -ForegroundColor Yellow
            $firmwareOutDir = Join-Path $root  ".."
            $firmwareOutDir = Join-Path $firmwareOutDir "firmware"
            $firmwareOutDir = Join-Path $firmwareOutDir $slug
            if (-not (Test-Path $firmwareOutDir)) {
                New-Item -ItemType Directory -Path $firmwareOutDir | Out-Null
            }

            Write-Host "[$name] Copying binaries..." -ForegroundColor Yellow
            Copy-Item "$buildDir\bootloader\*.bin" $firmwareOutDir
            Write-Host "[$name] Copied bootloader" -ForegroundColor Yellow
            Copy-Item "$buildDir\partition_table\*.bin" $firmwareOutDir
            Write-Host "[$name] Copied partition table" -ForegroundColor Yellow
            $appBin = Get-ChildItem "$buildDir\*.bin" -Exclude "*bootloader*","*partition*" | Select-Object -First 1
            Copy-Item $appBin.FullName -Destination "$firmwareOutDir\firmware.bin"
            Write-Host "[$name] Copied app binary" -ForegroundColor Yellow    
                
            $result.Success = $true
            Write-Host "[$name] Build completed successfully!" -ForegroundColor Green
        }
        catch {
            $result.Error = $_.Exception.Message 
            Write-Host "[$name] Build failed: $($_.Exception.Message)" -ForegroundColor Red
        }

        return $result
    } -ArgumentList $pending.Name, $pending.Slug, $pending.Target, $scriptRootForJobs, $buildTimestampUtc, $pending.Defines
    $jobs += $job
}

# Wait for all jobs to complete and collect results
Write-Host ""
Write-Host "Waiting for builds to complete..." -ForegroundColor Cyan
$results = @($prepareFailures)
if ($jobs.Count -gt 0) { $results += @($jobs | Wait-Job | Receive-Job) }

$jobs | Remove-Job

# Display summary
Write-Host ""
Write-Host "========================================"
Write-Host "Build Summary"
Write-Host "========================================"

$successCount = 0
$failCount = 0

foreach ($result in $results) {
    if ($result.Success) {
        Write-Host "OK $($result.Name)" -ForegroundColor Green
        $successCount++
    }
    else {
        Write-Host "FAIL $($result.Name)" -ForegroundColor Red
        Write-Host "  Error: $($result.Error)" -ForegroundColor Red
        $failCount++
    }
}

Write-Host ""
Write-Host "Success: $successCount | Failed: $failCount" -ForegroundColor $(if ($failCount -eq 0) { "Green" } else { "Yellow" })

if ($failCount -eq 0) {
    Write-Host ""
    Write-Host "All boards built successfully!" -ForegroundColor Green
    
    # Create boards.zip with all files except boards.json
    Write-Host ""
    Write-Host "Creating boards.zip..." -ForegroundColor Cyan
    
    $zipPath = Join-Path $firmwareDir "boards.zip"
    
    # Remove existing zip if present
    if (Test-Path $zipPath) {
        Remove-Item $zipPath -Force
    }
    
    # Get all items in firmware directory (subdirectories only at this point)
    $itemsToZip = Get-ChildItem -Path $firmwareDir -Directory
    
    if ($itemsToZip.Count -gt 0) {
        # Create zip archive with all subdirectories
        Compress-Archive -Path ($itemsToZip | ForEach-Object { $_.FullName }) `
                        -DestinationPath $zipPath `
                        -CompressionLevel Optimal
        
        Write-Host "Created boards.zip successfully" -ForegroundColor Green
        
        # Delete the loose directories
        Write-Host "Cleaning up loose files..." -ForegroundColor Cyan
        
        $itemsToZip | ForEach-Object {
            Remove-Item $_.FullName -Recurse -Force
            Write-Host "  Removed: $($_.Name)" -ForegroundColor Gray
        }
        
        Write-Host "Cleanup completed" -ForegroundColor Green
    }
    else {
        Write-Host "Warning: No files to zip" -ForegroundColor Yellow
    }
    
    # Copy boards.json to firmware directory after cleanup
    Copy-Item $boardsJsonPath (Join-Path $firmwareDir "boards.json")

    # Generate FirmwareBuildTimestamp.cs
    Write-Host ""
    Write-Host "Generating FirmwareBuildTimestamp.cs..." -ForegroundColor Cyan

    # Use the same timestamp injected into the firmware so both sides are identical.
    
    $csContent = @"
// <auto-generated>
//   Generated by build_all.ps1 -- do not edit by hand.
// </auto-generated>

using System;

namespace Espmon
{
    public static class FirmwareBuild
    {
        public static readonly ushort VersionMajor = 4;
        public static readonly ushort VersionMinor = 1;
        public static readonly ulong Timestamp = (ulong)$buildTimestampUtc;
    }
}
"@

    $csOutputPath = Join-Path $firmwareDir "FirmwareBuildTimestamp.cs"

    Set-Content -Path $csOutputPath -Value $csContent -Encoding UTF8
    Write-Host "Written: $csOutputPath" -ForegroundColor Green
    Write-Host "  Timestamp (UTC): $buildTimestampUtc" -ForegroundColor Gray

    Write-Host ""
    Write-Host "Firmware package available in: $firmwareDir" -ForegroundColor Cyan
    Write-Host "  - boards.zip (firmware binaries)" -ForegroundColor Cyan
    Write-Host "  - boards.json (metadata)" -ForegroundColor Cyan
    Write-Host "  - FirmwareBuildTimestamp.cs (build stamp checked against devices)" -ForegroundColor Cyan
    exit 0
}
else {
    Write-Host ""
    Write-Host "Some boards failed to build. Check errors above." -ForegroundColor Red
    exit 1
}
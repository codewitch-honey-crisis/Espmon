# Builds libespmon to WebAssembly for the browser UI, only when its inputs changed.
#
# Output: <repo>\wasm (checked in, like firmware\):
#   libespmon.js, libespmon.wasm   embedded into Espmon.Service and served to browsers
#   libespmon.inputs.sha256        fingerprint of the inputs the output was built from
#
# The inputs are libespmon\ (minus its build folders) and common\. Changes are
# detected by content, the same way build-esp32.ps1 does it, so a normal build
# needs no Emscripten. When a rebuild is needed and no Emscripten SDK is
# installed yet, this script clones emsdk into <repo>\.emsdk (gitignored) and
# installs the version given by -EmsdkVersion.
#
# Needs: git, cmake and ninja. cmake/ninja come from PATH, or from the copies
# Visual Studio ships (found with vswhere).
#
# Pass -Force to rebuild regardless of the fingerprint (incremental: reuses
# libespmon\build-wasm). Pass -Clean for a full rebuild: deletes
# libespmon\build-wasm first so CMake reconfigures and every file recompiles.
# -Clean implies -Force.

param(
    [string]$EmsdkVersion = "latest",
    [switch]$Force,
    [switch]$Clean
)

if ($Clean) { $Force = $true }

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$inputDirs = @(
    Join-Path $scriptRoot "libespmon"
    Join-Path $scriptRoot "common"
)
$outputDir = Join-Path $scriptRoot "wasm"
$outputJs = Join-Path $outputDir "libespmon.js"
$outputWasm = Join-Path $outputDir "libespmon.wasm"
$stampPath = Join-Path $outputDir "libespmon.inputs.sha256"
$libDir = Join-Path $scriptRoot "libespmon"
$buildDir = Join-Path $libDir "build-wasm"
$emsdkDir = Join-Path $scriptRoot ".emsdk"

# Folders (anywhere under the input dirs) that are never inputs
$excludeFolders = @("build", "build-wasm", ".git", ".vs", ".vscode")

Write-Host "Checking if the WebAssembly build is needed..." -ForegroundColor Cyan

# Returns the input files under $Path, skipping the excluded folders.
function Get-InputFiles([string]$Path) {
    if (-not (Test-Path $Path)) {
        Write-Warning "Path does not exist: $Path"
        return @()
    }
    $root = (Resolve-Path $Path).Path.TrimEnd('\', '/')
    Get-ChildItem -Path $root -Recurse -File -ErrorAction SilentlyContinue | Where-Object {
        $relative = $_.FullName.Substring($root.Length + 1)
        $parts = $relative -split '[\\/]'
        $inExcluded = $false
        for ($i = 0; $i -lt $parts.Length - 1; $i++) {
            if ($excludeFolders -contains $parts[$i]) { $inExcluded = $true; break }
        }
        -not $inExcluded
    }
}

# One hash over every input file's path and content, line endings normalized
# (same scheme as build-esp32.ps1).
function Get-InputFingerprint {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $latin1 = [System.Text.Encoding]::GetEncoding(28591)
    $lines = [System.Collections.Generic.List[string]]::new()
    $base = (Resolve-Path $scriptRoot).Path.TrimEnd('\', '/')
    foreach ($dir in $inputDirs) {
        foreach ($file in Get-InputFiles $dir) {
            $bytes = [System.IO.File]::ReadAllBytes($file.FullName)
            $text = $latin1.GetString($bytes).Replace("`r`n", "`n")
            $hash = [System.BitConverter]::ToString($sha.ComputeHash($latin1.GetBytes($text))).Replace("-", "")
            $relative = $file.FullName.Substring($base.Length + 1).Replace('\', '/')
            $lines.Add("$relative $hash")
        }
    }
    if ($lines.Count -eq 0) { return $null }
    $sorted = $lines | Sort-Object -CaseSensitive
    $all = [System.Text.Encoding]::UTF8.GetBytes(($sorted -join "`n"))
    return [System.BitConverter]::ToString($sha.ComputeHash($all)).Replace("-", "").ToLowerInvariant()
}

# Finds a tool on PATH, else in Visual Studio's bundled CMake folder.
function Find-Tool([string]$Name, [string]$VsRelative) {
    $cmd = Get-Command $Name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $vs = & $vswhere -latest -prerelease -products * -property installationPath | Select-Object -First 1
        if ($vs) {
            $candidate = Join-Path $vs $VsRelative
            if (Test-Path $candidate) { return $candidate }
        }
    }
    return $null
}

# Makes sure an Emscripten SDK is installed in .emsdk and its environment is
# loaded into this process.
function Initialize-Emsdk {
    $emsdkBat = Join-Path $emsdkDir "emsdk.bat"
    if (-not (Test-Path $emsdkBat)) {
        Write-Host "Installing the Emscripten SDK into $emsdkDir ..." -ForegroundColor Yellow
        & git clone --depth 1 https://github.com/emscripten-core/emsdk.git $emsdkDir
        if ($LASTEXITCODE -ne 0) { throw "git clone of emsdk failed" }
    }
    $marker = Join-Path $emsdkDir ".espmon-installed"
    $installed = if (Test-Path $marker) { (Get-Content $marker -Raw).Trim() } else { "" }
    if ($installed -ne $EmsdkVersion) {
        Write-Host "emsdk install/activate $EmsdkVersion ..." -ForegroundColor Yellow
        & $emsdkBat install $EmsdkVersion
        if ($LASTEXITCODE -ne 0) { throw "emsdk install $EmsdkVersion failed" }
        & $emsdkBat activate $EmsdkVersion
        if ($LASTEXITCODE -ne 0) { throw "emsdk activate $EmsdkVersion failed" }
        [System.IO.File]::WriteAllText($marker, "$EmsdkVersion`n")
    }
    # Loads EMSDK, PATH etc. into this PowerShell session
    . (Join-Path $emsdkDir "emsdk_env.ps1") | Out-Null
    if (-not (Get-Command emcmake -ErrorAction SilentlyContinue)) {
        throw "emcmake not found after loading $emsdkDir\emsdk_env.ps1"
    }
}

Write-Host "Fingerprinting inputs..." -ForegroundColor Gray
foreach ($dir in $inputDirs) { Write-Host "  - $dir" -ForegroundColor Gray }
$fingerprint = Get-InputFingerprint
if (-not $fingerprint) {
    Write-Warning "No input files found!"
    exit 1
}

$shouldBuild = $true
if ($Force) {
    if ($Clean) { Write-Host "`n-Clean given. Full rebuild is required." -ForegroundColor Yellow }
    else { Write-Host "`n-Force given. Build is required." -ForegroundColor Yellow }
}
elseif (-not (Test-Path $outputJs) -or -not (Test-Path $outputWasm)) {
    Write-Host "`nlibespmon.js/.wasm do not exist. Build is required." -ForegroundColor Yellow
}
elseif (-not (Test-Path $stampPath)) {
    Write-Host "`nNo record of what libespmon.wasm was built from. Build is required." -ForegroundColor Yellow
}
elseif ((Get-Content $stampPath -Raw).Trim() -ne $fingerprint) {
    Write-Host "`nlibespmon inputs changed since libespmon.wasm was built. Build is required." -ForegroundColor Yellow
}
else {
    Write-Host "`nlibespmon.wasm is up to date. Build is not required." -ForegroundColor Green
    $shouldBuild = $false
}

if (-not $shouldBuild) {
    Write-Host "`nSkipping build." -ForegroundColor Green
    exit 0
}

# A failed build must not leave a stamp saying the old output matches the new inputs
if (Test-Path $stampPath) { Remove-Item $stampPath -Force }

try {
    $cmake = Find-Tool "cmake" "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
    if (-not $cmake) { throw "cmake not found on PATH or in Visual Studio" }
    $ninja = Find-Tool "ninja" "Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe"
    if (-not $ninja) { throw "ninja not found on PATH or in Visual Studio" }

    Initialize-Emsdk

    Write-Host "`n========================================" -ForegroundColor Cyan
    Write-Host "Building libespmon (WebAssembly)" -ForegroundColor Cyan
    Write-Host "  cmake: $cmake" -ForegroundColor Gray
    Write-Host "  ninja: $ninja" -ForegroundColor Gray
    Write-Host "========================================`n" -ForegroundColor Cyan

    if ($Clean -and (Test-Path $buildDir)) {
        Write-Host "Deleting $buildDir for a clean build..." -ForegroundColor Yellow
        Remove-Item $buildDir -Recurse -Force
    }

    & emcmake $cmake -S $libDir -B $buildDir -G Ninja "-DCMAKE_MAKE_PROGRAM=$ninja" -DCMAKE_BUILD_TYPE=Release
    if ($LASTEXITCODE -ne 0) { throw "CMake configure (emcmake) failed" }
    & $cmake --build $buildDir
    if ($LASTEXITCODE -ne 0) { throw "WebAssembly build failed" }

    if (-not (Test-Path $outputDir)) { New-Item -ItemType Directory -Path $outputDir | Out-Null }
    Copy-Item (Join-Path $buildDir "libespmon.js") $outputJs -Force
    Copy-Item (Join-Path $buildDir "libespmon.wasm") $outputWasm -Force
}
catch {
    Write-Host "ERROR: $_" -ForegroundColor Red
    exit 1
}

# Record what this output was built from
$fingerprint = Get-InputFingerprint
[System.IO.File]::WriteAllText($stampPath, "$fingerprint`n", [System.Text.UTF8Encoding]::new($false))
Write-Host "Recorded libespmon inputs in $stampPath" -ForegroundColor Gray
Write-Host "`nBuild completed successfully!" -ForegroundColor Green
# Runs espmon-esp32\build_all.ps1 only when the firmware's inputs changed.
#
# The inputs are the firmware sources: espmon-esp32 (boards.json, build_all.ps1,
# shared\, htcw_buffers\, ...) and common\. espmon-esp32\boards\ is not an input:
# build_all.ps1 generates it from boards.json, and ESP-IDF downloads components
# into it.
#
# Changes are detected by content, not timestamps. A fingerprint of every input
# file is saved next to boards.zip after a successful build, and the next run
# rebuilds only if the fingerprint differs. Timestamps were unreliable here:
# files that are regenerated with the same content, or extracted from archives
# with dates in the future, made every build look out of date.

# Define paths
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$inputDirs = @(
    Join-Path $scriptRoot "espmon-esp32"
    Join-Path $scriptRoot "common"
)
# Output: <repo>\firmware (boards.zip, boards.json, FirmwareBuildTimestamp.cs)
$outputDir = Join-Path $scriptRoot "firmware"
$boardsZip = Join-Path $outputDir "boards.zip"
$stampPath = Join-Path $outputDir "boards.inputs.sha256"
$buildScript = Join-Path $scriptRoot "espmon-esp32\build_all.ps1"

# Folders (anywhere under the input dirs) that are never inputs
$excludeFolders = @("boards", "build", "managed_components", "firmware", ".git", ".vs", ".vscode")

Write-Host "Checking if build is needed..." -ForegroundColor Cyan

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
        # Every part but the last is a folder name
        $inExcluded = $false
        for ($i = 0; $i -lt $parts.Length - 1; $i++) {
            if ($excludeFolders -contains $parts[$i]) { $inExcluded = $true; break }
        }
        -not $inExcluded
    }
}

# One hash over every input file's path and content. Line endings are
# normalized so a checkout with CRLF and one with LF agree.
function Get-InputFingerprint {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    # ISO-8859-1 maps every byte to one char and back, so binary files survive the
    # round trip. (Encoding.Latin1 itself needs .NET 5; this runs in Windows PowerShell.)
    $latin1 = [System.Text.Encoding]::GetEncoding(28591)
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($dir in $inputDirs) {
        $base = (Resolve-Path $scriptRoot).Path.TrimEnd('\', '/')
        foreach ($file in Get-InputFiles $dir) {
            $bytes = [System.IO.File]::ReadAllBytes($file.FullName)
            $text = $latin1.GetString($bytes).Replace("`r`n", "`n")
            $hash = [System.BitConverter]::ToString($sha.ComputeHash($latin1.GetBytes($text))).Replace("-", "")
            $relative = $file.FullName.Substring($base.Length + 1).Replace('\', '/')
            $lines.Add("$relative $hash")
        }
    }
    if ($lines.Count -eq 0) { return $null }
    # Sort so the fingerprint doesn't depend on the order files are listed in
    $sorted = $lines | Sort-Object -CaseSensitive
    $all = [System.Text.Encoding]::UTF8.GetBytes(($sorted -join "`n"))
    return [System.BitConverter]::ToString($sha.ComputeHash($all)).Replace("-", "").ToLowerInvariant()
}

Write-Host "Fingerprinting inputs..." -ForegroundColor Gray
foreach ($dir in $inputDirs) { Write-Host "  - $dir" -ForegroundColor Gray }
$fingerprint = Get-InputFingerprint
if (-not $fingerprint) {
    Write-Warning "No input files found!"
    exit 1
}

$shouldBuild = $true
if (-not (Test-Path $boardsZip)) {
    Write-Host "`nboards.zip does not exist. Build is required." -ForegroundColor Yellow
}
elseif (-not (Test-Path $stampPath)) {
    Write-Host "`nNo record of what boards.zip was built from. Build is required." -ForegroundColor Yellow
}
elseif ((Get-Content $stampPath -Raw).Trim() -ne $fingerprint) {
    Write-Host "`nFirmware inputs changed since boards.zip was built. Build is required." -ForegroundColor Yellow
}
else {
    Write-Host "`nboards.zip is up to date. Build is not required." -ForegroundColor Green
    $shouldBuild = $false
}

# Execute build if needed
if ($shouldBuild) {
    Write-Host "`n========================================" -ForegroundColor Cyan
    Write-Host "Running build script: $buildScript" -ForegroundColor Cyan
    Write-Host "========================================`n" -ForegroundColor Cyan

    if (-not (Test-Path $buildScript)) {
        Write-Error "Build script not found: $buildScript"
        exit 1
    }

    # A failed build must not leave a stamp saying the old zip matches the new inputs
    if (Test-Path $stampPath) { Remove-Item $stampPath -Force }

    # Execute the build script
    & $buildScript

    # Check if build was successful
    if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) {
        Write-Error "Build script failed with exit code: $LASTEXITCODE"
        exit $LASTEXITCODE
    }

    # Record what this boards.zip was built from. The fingerprint is taken again
    # after the build: build_all.ps1 regenerates files in shared\main, and if that
    # changed them, the new content is what the firmware was built from.
    $fingerprint = Get-InputFingerprint
    [System.IO.File]::WriteAllText($stampPath, "$fingerprint`n", [System.Text.UTF8Encoding]::new($false))
    Write-Host "Recorded firmware inputs in $stampPath" -ForegroundColor Gray
} else {
    Write-Host "`nSkipping build." -ForegroundColor Green
}

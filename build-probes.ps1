# Runs espmon-probes\build_probes.ps1 only when the probes' inputs changed.
#
# The probes are a separate build from the Espmon firmware (build-esp32.ps1):
# they change rarely, and changing them must not rebuild the firmware (which
# would give it a new build stamp and get every device auto-upgraded). Their
# inputs are espmon-probes\ and espmon-esp32\boards.json, which the probes take
# their board ids from.
#
# Output: <repo>\firmware\probes.zip and probes.json. Espmon.Service embeds them
# when present; without them, the app just doesn't offer "Autodetect".
#
# Changes are detected by content, the same way as build-esp32.ps1.

# Define paths
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$inputDirs = @(
    Join-Path $scriptRoot "espmon-probes"
    Join-Path $scriptRoot "espmon-esp32\boards.json"
)
$outputDir = Join-Path $scriptRoot "firmware"
$probesZip = Join-Path $outputDir "probes.zip"
$stampPath = Join-Path $outputDir "probes.inputs.sha256"
$buildScript = Join-Path $scriptRoot "espmon-probes\build_probes.ps1"

# Folders (anywhere under the input dirs) that are never inputs
$excludeFolders = @("build", "managed_components", "out", ".git", ".vs", ".vscode")

Write-Host "Checking if a probe build is needed..." -ForegroundColor Cyan

# Returns the input files under $Path, skipping the excluded folders.
function Get-InputFiles([string]$Path) {
    if (-not (Test-Path $Path)) {
        Write-Warning "Path does not exist: $Path"
        return @()
    }
    if (Test-Path $Path -PathType Leaf) { return @(Get-Item $Path) }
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

Write-Host "Fingerprinting probe inputs..." -ForegroundColor Gray
foreach ($dir in $inputDirs) { Write-Host "  - $dir" -ForegroundColor Gray }
$fingerprint = Get-InputFingerprint
if (-not $fingerprint) {
    Write-Warning "No input files found!"
    exit 1
}

$shouldBuild = $true
if (-not (Test-Path $probesZip)) {
    Write-Host "`nprobes.zip does not exist. Build is required." -ForegroundColor Yellow
}
elseif (-not (Test-Path $stampPath)) {
    Write-Host "`nNo record of what probes.zip was built from. Build is required." -ForegroundColor Yellow
}
elseif ((Get-Content $stampPath -Raw).Trim() -ne $fingerprint) {
    Write-Host "`nProbe inputs changed since probes.zip was built. Build is required." -ForegroundColor Yellow
}
else {
    Write-Host "`nprobes.zip is up to date. Build is not required." -ForegroundColor Green
    $shouldBuild = $false
}

if ($shouldBuild) {
    if (-not (Test-Path $buildScript)) {
        Write-Error "Build script not found: $buildScript"
        exit 1
    }
    # A failed build must not leave a stamp saying the old zip matches the new inputs
    if (Test-Path $stampPath) { Remove-Item $stampPath -Force }
    & $buildScript
    if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) {
        Write-Error "Probe build failed with exit code: $LASTEXITCODE"
        exit $LASTEXITCODE
    }
    # Taken again after the build: build_probes.ps1 regenerates main\board_ids.h.
    $fingerprint = Get-InputFingerprint
    [System.IO.File]::WriteAllText($stampPath, "$fingerprint`n", [System.Text.UTF8Encoding]::new($false))
    Write-Host "Recorded probe inputs in $stampPath" -ForegroundColor Gray
}

<#
.SYNOPSIS
    Installs nwzl (pass-the-paper) on Windows from GitHub Releases with strict SHA-256 verification.
.PARAMETER Version
    Optional release tag or version (e.g., "v1.1.0" or "1.1.0"). Defaults to the latest release.
.PARAMETER InstallDir
    Destination directory. Defaults to "$env:LOCALAPPDATA\nwzl".
.PARAMETER Net10
    Install the framework-dependent win-x64-net10 package instead of the self-contained build.
.PARAMETER AddToPath
    Add InstallDir to the current user's PATH environment variable.
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$InstallDir = "",
    [switch]$Net10,
    [switch]$AddToPath
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$Repo = "Yabuki0707/pass-the-paper"
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:LOCALAPPDATA "nwzl"
}

$Flavor = if ($Net10) { "win-x64-net10" } else { "win-x64-self-contained" }
$AssetSuffix = "$Flavor.zip"

$Headers = @{
    "User-Agent" = "nwzl-installer"
    "Accept"     = "application/vnd.github+json"
}

function Get-ReleaseMetadata {
    param([string]$RequestedVersion)
    if ([string]::IsNullOrWhiteSpace($RequestedVersion)) {
        $uri = "https://api.github.com/repos/$Repo/releases/latest"
        return Invoke-RestMethod -Uri $uri -Headers $Headers -Method Get
    }

    $candidates = @($RequestedVersion)
    if (-not $RequestedVersion.StartsWith("v")) {
        $candidates += "v$RequestedVersion"
    }
    foreach ($tag in $candidates) {
        $uri = "https://api.github.com/repos/$Repo/releases/tags/$tag"
        try {
            return Invoke-RestMethod -Uri $uri -Headers $Headers -Method Get
        } catch {
            # Try next tag variant.
        }
    }
    throw "Could not find GitHub release '$RequestedVersion' in $Repo."
}

Write-Host "Fetching release metadata from $Repo..."
$Release = Get-ReleaseMetadata -RequestedVersion $Version
$TagName = $Release.tag_name
if (-not $TagName) {
    throw "Release metadata did not include a tag_name."
}

$ArchiveAsset = $Release.assets | Where-Object { $_.name -like "*$AssetSuffix" } | Select-Object -First 1
if (-not $ArchiveAsset) {
    throw "Release $TagName does not contain an asset matching '*$AssetSuffix'."
}

$SumsAsset = $Release.assets | Where-Object { $_.name -eq "SHA256SUMS.txt" } | Select-Object -First 1
if (-not $SumsAsset) {
    throw "Release $TagName is missing SHA256SUMS.txt; aborting unverified install."
}

$TempDir = Join-Path ([IO.Path]::GetTempPath()) ("nwzl-install-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $TempDir -Force | Out-Null

try {
    $ArchivePath = Join-Path $TempDir $ArchiveAsset.name
    $SumsPath = Join-Path $TempDir "SHA256SUMS.txt"

    Write-Host "Downloading $($ArchiveAsset.name) ($TagName)..."
    Invoke-WebRequest -Uri $ArchiveAsset.browser_download_url -Headers $Headers -OutFile $ArchivePath -UseBasicParsing

    Write-Host "Downloading SHA256SUMS.txt..."
    Invoke-WebRequest -Uri $SumsAsset.browser_download_url -Headers $Headers -OutFile $SumsPath -UseBasicParsing

    $ExpectedHash = $null
    foreach ($line in Get-Content -Path $SumsPath) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
        # Supports standard "<hash>  <filename>" and "<hash> *<filename>" formats.
        if ($trimmed -match "^([0-9a-fA-F]{64})\s+\*?(.+)$") {
            $hash = $Matches[1].ToLowerInvariant()
            $file = [IO.Path]::GetFileName($Matches[2].Trim())
            if ($file -eq $ArchiveAsset.name) {
                $ExpectedHash = $hash
                break
            }
        }
    }

    if (-not $ExpectedHash) {
        throw "No SHA-256 entry found for '$($ArchiveAsset.name)' in SHA256SUMS.txt."
    }

    $ActualHash = (Get-FileHash -Path $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($ActualHash -ne $ExpectedHash) {
        throw "SHA-256 verification FAILED for $($ArchiveAsset.name)! Expected $ExpectedHash, got $ActualHash."
    }
    Write-Host "SHA-256 verified: $ActualHash"

    $ExtractDir = Join-Path $TempDir "extracted"
    New-Item -ItemType Directory -Path $ExtractDir -Force | Out-Null
    Expand-Archive -Path $ArchivePath -DestinationPath $ExtractDir -Force

    # Handle archives that wrap contents inside a single top-level directory.
    $SourceDir = $ExtractDir
    $TopItems = @(Get-ChildItem -Path $ExtractDir)
    if ($TopItems.Count -eq 1 -and $TopItems[0].PSIsContainer -and -not (Test-Path (Join-Path $ExtractDir "nwzl.exe"))) {
        $SourceDir = $TopItems[0].FullName
    }

    if (-not (Test-Path (Join-Path $SourceDir "nwzl.exe"))) {
        throw "Extracted archive does not contain nwzl.exe."
    }

    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    Copy-Item -Path (Join-Path $SourceDir "*") -Destination $InstallDir -Recurse -Force

    if ($AddToPath) {
        $UserPath = [Environment]::GetEnvironmentVariable("Path", "User")
        if ($null -eq $UserPath) { $UserPath = "" }
        $Entries = @($UserPath.Split(';') | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $NormalizedInstall = $InstallDir.TrimEnd('\')
        $Exists = $false
        foreach ($entry in $Entries) {
            if ($entry.TrimEnd('\').Equals($NormalizedInstall, [StringComparison]::OrdinalIgnoreCase)) {
                $Exists = $true
                break
            }
        }
        if (-not $Exists) {
            $NewPath = if ($Entries.Count -gt 0) { ($Entries -join ";") + ";" + $InstallDir } else { $InstallDir }
            [Environment]::SetEnvironmentVariable("Path", $NewPath, "User")
            Write-Host "Added $InstallDir to User PATH (restart your terminal for global availability)."
        } else {
            Write-Host "$InstallDir is already in User PATH."
        }
        if ($env:Path -notlike "*$NormalizedInstall*") {
            $env:Path = "$env:Path;$InstallDir"
        }
    }

    $ExePath = Join-Path $InstallDir "nwzl.exe"
    Write-Host ""
    Write-Host "Installed nwzl $TagName to $InstallDir"
    Write-Host "Next steps:"
    if ($AddToPath) {
        Write-Host "  nwzl init --dir ./local"
        Write-Host "  nwzl doctor --config ./local/nwzl.json"
    } else {
        Write-Host "  & '$ExePath' init --dir ./local"
        Write-Host "  & '$ExePath' doctor --config ./local/nwzl.json"
        Write-Host "  (Re-run with -AddToPath to add nwzl to your User PATH.)"
    }
} finally {
    if (Test-Path $TempDir) {
        Remove-Item -Path $TempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

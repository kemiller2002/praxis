param(
    [string]$Version,
    [string]$InstallBase = $(if ($env:ECHELON_HOME) { $env:ECHELON_HOME } else { Join-Path $HOME ".echelon" }),
    [switch]$NoActivate
)

$ErrorActionPreference = "Stop"
$repo = "kemiller2002/praxis"

function Invoke-Download([string]$uri, [string]$outFile) {
    # Retries any failure with exponential backoff, then fails clearly.
    # PRAXIS_DOWNLOAD_ATTEMPTS (default 5) and PRAXIS_DOWNLOAD_RETRY_DELAY
    # (whole seconds, default 2) tune it; checksum verification is unaffected.
    $attempts = 0
    if (-not [int]::TryParse($env:PRAXIS_DOWNLOAD_ATTEMPTS, [ref]$attempts) -or $attempts -lt 1) { $attempts = 5 }
    $delay = 0
    if (-not [int]::TryParse($env:PRAXIS_DOWNLOAD_RETRY_DELAY, [ref]$delay) -or $delay -lt 0) { $delay = 2 }
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $outFile
            return
        }
        catch {
            if ($attempt -ge $attempts) {
                throw "Could not download $uri after $attempt attempt(s): $($_.Exception.Message)"
            }
            [Console]::Error.WriteLine("Download attempt $attempt of $attempts failed for $uri; retrying in ${delay}s.")
            Start-Sleep -Seconds $delay
            $delay = $delay * 2
        }
    }
}

if (-not $Version) {
    $release = Invoke-RestMethod -Headers @{ "User-Agent" = "echelon-installer" } -Uri "https://api.github.com/repos/$repo/releases/latest"
    $Version = $release.tag_name -replace '^v', ''
}

# The version becomes part of a download address and a path, where anything
# else, such as `1/../..`, could name another repository or directory.
if ($Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+\z') {
    throw "'$Version' is not an exact MAJOR.MINOR.PATCH version."
}

$asset = "praxis-win-x64.zip"
$baseUrl = if ($env:ECHELON_RELEASE_BASE_URL) { $env:ECHELON_RELEASE_BASE_URL.TrimEnd('/') } else { "https://github.com/$repo/releases/download/v$Version" }
$temp = Join-Path ([IO.Path]::GetTempPath()) ("praxis-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $temp | Out-Null

try {
    $archive = Join-Path $temp $asset
    $checksums = Join-Path $temp "native-checksums.txt"
    Invoke-Download "$baseUrl/$asset" $archive
    Invoke-Download "$baseUrl/native-checksums.txt" $checksums

    $line = Get-Content $checksums | Where-Object { $_ -match ("\s" + [Regex]::Escape($asset) + "$") } | Select-Object -First 1
    if (-not $line) { throw "No checksum found for $asset." }

    $expected = ($line -split '\s+')[0].ToLowerInvariant()
    $actual = (Get-FileHash -Algorithm SHA256 $archive).Hash.ToLowerInvariant()
    if ($expected -ne $actual) { throw "Checksum verification failed for $asset." }

    Expand-Archive -Path $archive -DestinationPath $temp -Force
    $sourceRoot = Join-Path $temp "praxis-win-x64"
    # A full path: .NET resolves a relative one against another directory.
    $toolRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath((Join-Path $InstallBase "tools\praxis"))
    $target = Join-Path $toolRoot $Version
    $binDir = Join-Path $InstallBase "bin"

    New-Item -ItemType Directory -Force -Path $toolRoot, $binDir | Out-Null
    $nativeCmd = Join-Path $target "praxis.cmd"
    $nativeExe = Join-Path $target "praxis-bin.exe"
    $versionFile = Join-Path $target "VERSION"
    if (-not (Test-Path $target)) {
        # Copied beside the target, then renamed: the version directory is
        # either complete or absent, even when an install is interrupted.
        $staged = Join-Path $toolRoot (".install-" + [Guid]::NewGuid().ToString("N"))
        try {
            Copy-Item -Recurse -Force $sourceRoot $staged
            [IO.Directory]::Move($staged, $target)
        }
        catch {
            # Another install may have created the target meanwhile; its copy
            # is as good as this one.
            if (-not (Test-Path $target)) { throw }
        }
        finally {
            if (Test-Path $staged) { Remove-Item -Recurse -Force $staged }
        }
    }
    if (-not (Test-Path $nativeCmd) -or -not (Test-Path $nativeExe) -or -not (Test-Path $versionFile)) {
        throw "Existing Praxis $Version installation is incomplete. Remove $target and retry."
    }

    if ($NoActivate) {
        # A project's pinned praxis launcher installs its version side by side
        # without changing which version the user's global commands run.
        Write-Host "Installed Praxis $Version to $target (not activated)"
        return
    }

    foreach ($name in @("praxis", "ros")) {
        $cmd = Join-Path $binDir "$name.cmd"
        $cmdContent = "@echo off" + [Environment]::NewLine + 'call "' + $nativeCmd + '" %*' + [Environment]::NewLine
        Set-Content -Encoding Ascii -Path $cmd -Value $cmdContent
    }

    Copy-Item -Force (Join-Path $target "echelon.ps1") (Join-Path $binDir "echelon.ps1")
    $echelonCmd = Join-Path $binDir "echelon.cmd"
    $echelonContent = "@echo off" + [Environment]::NewLine + "setlocal" + [Environment]::NewLine + 'set "ECHELON_HOME=%~dp0.."' + [Environment]::NewLine + 'powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0echelon.ps1" %*' + [Environment]::NewLine + "endlocal" + [Environment]::NewLine
    Set-Content -Encoding Ascii -Path $echelonCmd -Value $echelonContent

    Set-Content -Encoding Ascii -Path (Join-Path $toolRoot "current-version") -Value $Version

    Write-Host "Installed Praxis $Version to $target"
    Write-Host "Commands: praxis (with the legacy ros compatibility alias) and echelon under $binDir"
    Write-Host "Add $binDir to PATH if it is not already present."
}
finally {
    if (Test-Path $temp) { Remove-Item -Recurse -Force $temp }
}

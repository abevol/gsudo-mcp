[CmdletBinding()]
param(
    [string]$Client = 'auto',
    [ValidateSet('guarded', 'strict')]
    [string]$Mode = 'guarded',
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'gsudo-mcp\bin'),
    [string]$Version = 'latest',
    [string]$Repo = 'abevol/gsudo-mcp',
    [string]$Policy = '',
    [switch]$NoPath,
    [switch]$DryRun,
    [switch]$SkipDoctor
)

$ErrorActionPreference = 'Stop'

function Get-TargetRid {
    try {
        $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        if ($arch -eq 'Arm64') {
            return 'win-arm64'
        }
    } catch {
        if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') {
            return 'win-arm64'
        }
    }
    return 'win-x64'
}

function Ensure-UserPath {
    param([string]$DirPath)
    $normalizedTarget = $DirPath.TrimEnd('\')
    $currentUserPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @()
    if ($currentUserPath) {
        $entries = $currentUserPath -split ';' | Where-Object { $_.Trim() -ne '' }
    }
    $alreadyPresent = $false
    foreach ($entry in $entries) {
        if ($entry.Trim().TrimEnd('\') -ieq $normalizedTarget) {
            $alreadyPresent = $true
            break
        }
    }
    if (-not $alreadyPresent) {
        $newUserPath = if ($entries.Count -gt 0) { ($entries -join ';') + ';' + $DirPath } else { $DirPath }
        [Environment]::SetEnvironmentVariable('Path', $newUserPath, 'User')
        Write-Host "==> Added $DirPath to User PATH."
    }
    $sessionEntries = ($env:PATH -split ';') | Where-Object { $_.Trim() -ne '' }
    if (-not ($sessionEntries | Where-Object { $_.Trim().TrimEnd('\') -ieq $normalizedTarget })) {
        $env:PATH = "$DirPath;$env:PATH"
    }
}

function Install-FromLocalRepo {
    param(
        [string]$RepoRoot,
        [string]$TargetDir
    )
    $csproj = Join-Path $RepoRoot 'src\GsudoMcp\GsudoMcp.csproj'
    Write-Host "==> Publishing local gsudo-mcp to $TargetDir ..."
    dotnet publish $csproj -c Release -o $TargetDir --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }
}

function Install-FromRemote {
    param(
        [string]$Repository,
        [string]$TargetVersion,
        [string]$TargetDir
    )
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $rid = Get-TargetRid
    $apiUrl = if ($TargetVersion -eq 'latest') {
        "https://api.github.com/repos/$Repository/releases/latest"
    } else {
        "https://api.github.com/repos/$Repository/releases/tags/$TargetVersion"
    }

    $headers = @{
        'User-Agent' = 'gsudo-mcp-installer'
        'Accept'     = 'application/vnd.github+json'
    }

    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("gsudo-mcp-install-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

    try {
        $release = $null
        try {
            $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers -UseBasicParsing
        } catch {
            $release = $null
        }

        $zipAsset = $null
        $sumsAsset = $null
        if ($release -and $release.assets) {
            $zipPattern = "^gsudo-mcp-.*-$([regex]::Escape($rid))\.zip$"
            $zipAsset = $release.assets | Where-Object { $_.name -match $zipPattern } | Select-Object -First 1
            $sumsAsset = $release.assets | Where-Object { $_.name -eq 'SHA256SUMS.txt' } | Select-Object -First 1
        }

        if ($zipAsset) {
            $zipPath = Join-Path $tempRoot $zipAsset.name
            Write-Host "==> Downloading $($zipAsset.name) ($($release.tag_name)) ..."
            Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $zipPath -Headers $headers -UseBasicParsing

            if ($sumsAsset) {
                $sumsPath = Join-Path $tempRoot 'SHA256SUMS.txt'
                Invoke-WebRequest -Uri $sumsAsset.browser_download_url -OutFile $sumsPath -Headers $headers -UseBasicParsing
                $expectedLine = Get-Content -LiteralPath $sumsPath | Where-Object { $_ -match ("\s+" + [regex]::Escape($zipAsset.name) + "$") } | Select-Object -First 1
                if (-not $expectedLine) {
                    throw "SHA256SUMS.txt does not contain checksum for $($zipAsset.name)."
                }
                $expectedHash = ($expectedLine -split '\s+')[0].Trim().ToLowerInvariant()
                $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($actualHash -ne $expectedHash) {
                    throw "SHA256 verification failed for $($zipAsset.name). Expected $expectedHash, got $actualHash."
                }
                Write-Host "==> SHA256 verified ($actualHash)."
            }

            New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
            Expand-Archive -LiteralPath $zipPath -DestinationPath $TargetDir -Force
            return
        }

        $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
        if (-not $dotnetCmd) {
            throw "No prebuilt release asset found for $rid and .NET SDK ('dotnet') is not installed."
        }

        $branchOrTag = if ($TargetVersion -eq 'latest') { 'refs/heads/main' } else { "refs/tags/$TargetVersion" }
        $srcZipUrl = "https://github.com/$Repository/archive/$branchOrTag.zip"
        $srcZipPath = Join-Path $tempRoot 'source.zip'
        $extractDir = Join-Path $tempRoot 'src'

        Write-Host "==> No matching release asset found; falling back to source build ($srcZipUrl) ..."
        Invoke-WebRequest -Uri $srcZipUrl -OutFile $srcZipPath -Headers $headers -UseBasicParsing
        Expand-Archive -LiteralPath $srcZipPath -DestinationPath $extractDir -Force

        $csprojFile = Get-ChildItem -Path $extractDir -Recurse -Filter 'GsudoMcp.csproj' | Select-Object -First 1
        if (-not $csprojFile) {
            throw "Could not locate GsudoMcp.csproj inside downloaded archive."
        }

        dotnet publish $csprojFile.FullName -c Release -r $rid --self-contained false -o $TargetDir --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish from source failed with exit code $LASTEXITCODE"
        }
    } finally {
        if (Test-Path $tempRoot) {
            Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$localRepoRoot = $null
if ($PSScriptRoot) {
    $candidateRoot = Split-Path -Parent $PSScriptRoot
    if (Test-Path (Join-Path $candidateRoot 'src\GsudoMcp\GsudoMcp.csproj')) {
        $localRepoRoot = $candidateRoot
    }
}

if ($localRepoRoot -and ($Version -eq 'latest')) {
    Install-FromLocalRepo -RepoRoot $localRepoRoot -TargetDir $InstallDir
} else {
    Install-FromRemote -Repository $Repo -TargetVersion $Version -TargetDir $InstallDir
}

$exePath = Join-Path $InstallDir 'gsudo-mcp.exe'
if (-not (Test-Path $exePath)) {
    throw "Expected binary not found after installation: $exePath"
}

if (-not $NoPath -and -not $DryRun) {
    Ensure-UserPath -DirPath $InstallDir
}

if ($Client -ne 'none') {
    Write-Host "==> Configuring AI agent client(s): $Client (mode=$Mode) ..."
    $installArgs = @('install', '--client', $Client, '--mode', $Mode, '--command', $exePath)
    if ($Policy) {
        $installArgs += @('--policy', $Policy)
    }
    if ($DryRun) {
        $installArgs += '--dry-run'
    }
    & $exePath @installArgs
    if ($LASTEXITCODE -ne 0) {
        throw "gsudo-mcp install failed with exit code $LASTEXITCODE"
    }
}

if (-not $SkipDoctor) {
    Write-Host "==> Running gsudo-mcp doctor ..."
    & $exePath doctor
}

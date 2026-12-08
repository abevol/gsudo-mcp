[CmdletBinding()]
param(
    [string]$Client = 'all',
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'gsudo-mcp\bin'),
    [switch]$KeepPath,
    [switch]$PurgeData,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

function Remove-FromUserPath {
    param(
        [string]$DirPath,
        [bool]$IsDryRun
    )

    $normalizedTarget = $DirPath.TrimEnd('\')
    $currentUserPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    if (-not $currentUserPath) {
        return
    }

    $entries = $currentUserPath -split ';' | Where-Object { $_.Trim() -ne '' }
    $kept = New-Object System.Collections.Generic.List[string]
    $removed = $false

    foreach ($entry in $entries) {
        if ($entry.Trim().TrimEnd('\') -ieq $normalizedTarget) {
            $removed = $true
        } else {
            $kept.Add($entry)
        }
    }

    if ($removed) {
        if ($IsDryRun) {
            Write-Host "[dry-run] Would remove $DirPath from User PATH."
        } else {
            $nextUserPath = ($kept -join ';')
            [Environment]::SetEnvironmentVariable('Path', $nextUserPath, 'User')
            Write-Host "==> Removed $DirPath from User PATH."

            $sessionKept = ($env:PATH -split ';') | Where-Object {
                $_.Trim() -ne '' -and ($_.Trim().TrimEnd('\') -ine $normalizedTarget)
            }
            $env:PATH = ($sessionKept -join ';')
        }
    }
}

$exeCandidate = Join-Path $InstallDir 'gsudo-mcp.exe'
if (-not (Test-Path -LiteralPath $exeCandidate)) {
    $cmd = Get-Command 'gsudo-mcp.exe' -ErrorAction SilentlyContinue
    if (-not $cmd) {
        $cmd = Get-Command 'gsudo-mcp' -ErrorAction SilentlyContinue
    }
    if ($cmd) {
        $exeCandidate = $cmd.Source
    } else {
        $exeCandidate = $null
    }
}

if ($Client -ne 'none') {
    if ($exeCandidate -and (Test-Path -LiteralPath $exeCandidate)) {
        Write-Host "==> Removing gsudo entries from AI agent client configs ($Client) ..."
        $uninstallArgs = @('uninstall', '--client', $Client)
        if ($DryRun) {
            $uninstallArgs += '--dry-run'
        }
        & $exeCandidate @uninstallArgs
        if ($LASTEXITCODE -ne 0) {
            throw "gsudo-mcp uninstall failed with exit code $LASTEXITCODE"
        }
    } else {
        Write-Host "==> gsudo-mcp binary not found; skipping automatic client config cleanup."
    }
}

if (-not $KeepPath) {
    Remove-FromUserPath -DirPath $InstallDir -IsDryRun ([bool]$DryRun)
}

if (Test-Path -LiteralPath $InstallDir) {
    if ($DryRun) {
        Write-Host "[dry-run] Would remove directory: $InstallDir"
    } else {
        Write-Host "==> Removing installed binary directory: $InstallDir ..."
        try {
            Remove-Item -LiteralPath $InstallDir -Recurse -Force
        } catch {
            throw "Failed to remove '$InstallDir'. Close any running AI agent clients using gsudo-mcp and retry. Details: $_"
        }
    }
}

$parentDir = Split-Path -Parent $InstallDir
if ($parentDir -and ((Split-Path -Leaf $parentDir) -ieq 'gsudo-mcp') -and (Test-Path -LiteralPath $parentDir)) {
    if ($PurgeData) {
        if ($DryRun) {
            Write-Host "[dry-run] Would purge data directory: $parentDir"
        } else {
            Write-Host "==> Purging data and audit logs directory: $parentDir ..."
            Remove-Item -LiteralPath $parentDir -Recurse -Force
        }
    } else {
        $remaining = Get-ChildItem -LiteralPath $parentDir -Force -ErrorAction SilentlyContinue
        if (-not $remaining) {
            if ($DryRun) {
                Write-Host "[dry-run] Would remove empty parent directory: $parentDir"
            } else {
                Remove-Item -LiteralPath $parentDir -Force
            }
        } else {
            Write-Host "==> Preserved data/audit directory: $parentDir (pass -PurgeData to remove it)."
        }
    }
}

if ($DryRun) {
    Write-Host "==> Dry run complete. No files or configurations were modified."
} else {
    Write-Host "==> Uninstall complete. Restart your AI agent client(s) if they were running."
}

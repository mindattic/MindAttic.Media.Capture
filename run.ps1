#Requires -Version 5.1
<#
.SYNOPSIS
    MindAttic.Media.Capture's run menu: 1) Redeploy  2) Run Debug  3) Run Release  (the MindAttic standard, MAT-T279).

.DESCRIPTION
    A thin wrapper over the shared deploy-lib.ps1 (Invoke-AppRun, MAT-T300). run.bat beside it (written by
    deploy-lib.ps1's Write-RunBat) opens the same menu on a double-click.
      1) Redeploy     builds the capture agent (capture.exe) and the tray recorder (capture-tray.exe), Release,
                      framework-dependent, flat into <Release folder>\MindAttic.Media.Capture (R:\Apps, MAT-T550)
      2) Run Debug    the repo's Debug tray in this console; extra arguments pass through
      3) Run Release  the deployed capture-tray.exe, started the way a double-click would start it
    Picks combine: 13 is Deploy & Run. Unattended callers (agents, /deploy) pass -Redeploy: no switch opens the menu.

    Capture's own differences, in the override block below:
      - Plan publishes the agent and tray projects only, not single-file (the agent's Playwright driver sits beside
        it in .playwright).
      - PostBuild runs the tray with --write-settings-manifest so MindAttic Vault shows this build's settings.
      - After the Release build it stops the tray running from the deploy's Run folder (waiting out a recording),
        installs that build there (tools\install.ps1 -From: DesktopCapture finds capture.exe there, and the "MindAttic
        Media Capture" desktop shortcut opens the tray from there) and restarts the tray if it was running. Run is on
        deploy-lib's Keep list, so the swap itself never force-stops the tray mid-recording or an app's running export.

    Callers from before the shared menu: -Launch means -Redeploy -RunRelease, -Force means -Redeploy.

.EXAMPLE
    .\run.ps1                    the menu
    .\run.ps1 -Redeploy          build Release, deploy it and install it
    .\run.ps1 -Redeploy -RunRelease -DryRun
#>
param(
    [switch]$Redeploy,
    [switch]$RunDebug,
    [switch]$RunRelease,
    [switch]$DryRun,
    [switch]$Launch,
    [switch]$Force,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$AppArgs = @()
)
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot
$Override = @{
    Exe       = 'capture-tray.exe'
    Plan      = @{
        Kind    = 'script'
        Command = 'dotnet publish src\MindAttic.Media.Capture.Agent\MindAttic.Media.Capture.Agent.csproj -c {config} -o "{out}" -nologo -v q && dotnet publish src\MindAttic.Media.Capture.Tray\MindAttic.Media.Capture.Tray.csproj -c {config} -o "{out}" -nologo -v q'
    }
    PostBuild = {
        param($Config, $Out)
        $manifest = Start-Process -FilePath (Join-Path $Out 'capture-tray.exe') -ArgumentList '--write-settings-manifest' -WorkingDirectory $Out -Wait -PassThru
        if ($manifest.ExitCode -ne 0) { Write-Host "  (--write-settings-manifest exited $($manifest.ExitCode); the tray writes it on its next start)" -ForegroundColor DarkYellow }
        if ($Config -ne 'Release') { return }

        $bin = Join-Path $Out 'Run'
        $tray = Join-Path $bin 'capture-tray.exe'
        $legacyTray = Join-Path $env:LOCALAPPDATA 'MindAttic\Capture\bin\capture-tray.exe'
        $installedTray = @(Get-Process 'capture-tray' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $tray -or $_.Path -eq $legacyTray })
        $skipInstall = $false
        if ($installedTray.Count) {
            # Held open (FileShare::None) by the tray for as long as it's recording (Recorder.cs, M.CAPT-T53); a
            # crash releases the OS lock at once, so a stale file never wedges this check.
            $recordingLock = Join-Path $env:LOCALAPPDATA 'MindAttic\Capture\recording.lock'
            $deadline = (Get-Date).AddMinutes(5)
            $waiting = $false
            while (Test-Path -LiteralPath $recordingLock) {
                $locked = $true
                try { ([System.IO.File]::Open($recordingLock, 'Open', 'ReadWrite', 'None')).Close(); $locked = $false } catch [System.IO.IOException] { }
                if (-not $locked) { break }
                if ((Get-Date) -ge $deadline) {
                    Write-Host "  A recording is still active in the installed tray after waiting 5 minutes; skipping install so it isn't killed mid-recording. Re-run Redeploy once it finishes." -ForegroundColor Yellow
                    $skipInstall = $true
                    break
                }
                if (-not $waiting) { Write-Host "  Waiting for an active recording in the installed tray to finish before redeploying..." -ForegroundColor Yellow; $waiting = $true }
                Start-Sleep -Seconds 5
            }
        }
        if (-not $skipInstall) {
            $installedTray | Stop-Process -Force
            & (Join-Path $repoRoot 'tools\install.ps1') -From $Out
            if ($installedTray.Count) { Start-Process -FilePath $tray -WorkingDirectory $bin }
        }

    }
}

function Find-DeployLib {
    if ($env:MINDATTIC_DEPLOY_LIB -and (Test-Path -LiteralPath $env:MINDATTIC_DEPLOY_LIB)) { return $env:MINDATTIC_DEPLOY_LIB }
    $roots = @()
    $d = $PSScriptRoot
    while ($d) { $roots += $d; $d = Split-Path -Parent $d }
    $roots += 'D:\Projects\MindAttic'
    foreach ($r in $roots) {
        foreach ($rel in 'MindAttic.Agency\shared\deploy-lib.ps1', 'mindattic-agent-standard\shared\deploy-lib.ps1') {
            $p = Join-Path $r $rel
            if (Test-Path -LiteralPath $p) { return $p }
        }
    }
    throw 'deploy-lib.ps1 not found: clone MindAttic.Agency beside this repo, or set MINDATTIC_DEPLOY_LIB to its path.'
}

. (Find-DeployLib)
Invoke-AppRun -Repo $PSScriptRoot -Redeploy:($Redeploy -or $Launch -or $Force) -RunDebug:$RunDebug -RunRelease:($RunRelease -or $Launch) `
    -DryRun:$DryRun -AppArgs $AppArgs -Override $Override

# What run.ps1's Redeploy builds (M.CAPT-T356): the capture agent, the tray recorder, the UiHost and the Electron app,
# Release, all flat into -Out. It runs before the deploy folder is touched, so a failed step leaves the installed copy
# and the running tray as they were.
# .electron-files.txt in -Out lists the Electron app's files, which tools\install.ps1 -From leaves out of Run.
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Out = [IO.Path]::GetFullPath($Out).TrimEnd('\')

foreach ($p in 'MindAttic.Media.Capture.Agent', 'MindAttic.Media.Capture.Tray', 'MindAttic.Media.Capture.UiHost') {
    dotnet publish (Join-Path $root "src\$p\$p.csproj") -c Release -o $Out --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $p failed ($LASTEXITCODE)" }
}

# The kit writes its release to a folder of its own, and fails on a file name the builds above already hold (--beside).
$electron = "$Out.electron"
if (Test-Path -LiteralPath $electron) { Remove-Item -LiteralPath $electron -Recurse -Force }
try {
    Push-Location -LiteralPath (Join-Path $root 'src\MindAttic.Media.Capture.Electron')
    try {
        # npm.cmd, not npm.ps1, which can swallow the "--"; Continue so npm's stderr warnings don't end the script.
        & {
            $ErrorActionPreference = 'Continue'
            npm.cmd ci
            if ($LASTEXITCODE -ne 0) { throw "npm ci failed ($LASTEXITCODE)" }
            npm.cmd run dist -- --beside $Out --out $electron
            if ($LASTEXITCODE -ne 0) { throw "npm run dist failed ($LASTEXITCODE)" }
        }
    } finally { Pop-Location }
    $files = @(Get-ChildItem -LiteralPath $electron -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($electron.Length + 1) })
    Copy-Item -Path (Join-Path $electron '*') -Destination $Out -Recurse -Force
    Set-Content -LiteralPath (Join-Path $Out '.electron-files.txt') -Value $files -Encoding UTF8
} finally {
    Remove-Item -LiteralPath $electron -Recurse -Force -ErrorAction SilentlyContinue
}

# The deploy's swap force-stops a UiHost running from the deploy folder, so wait out its recording first. Giving up
# throws, which leaves the deploy folder and the tray as they were.
$deployed = Join-Path ($Out -replace '\.staging$', '') 'MindAttic.Media.Capture.UiHost.exe'
if (@(Get-Process 'MindAttic.Media.Capture.UiHost' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $deployed }).Count) {
    # Held open (FileShare.None) for as long as a recording runs (Recorder.cs).
    $lock = Join-Path $env:LOCALAPPDATA 'MindAttic\Capture\recording.lock'
    $deadline = (Get-Date).AddMinutes(5)
    while (Test-Path -LiteralPath $lock) {
        try { ([IO.File]::Open($lock, 'Open', 'ReadWrite', 'None')).Close(); break } catch [IO.IOException] { }
        if ((Get-Date) -ge $deadline) { throw 'The Electron app is still recording after 5 minutes; nothing was deployed. Re-run Redeploy once it finishes.' }
        Write-Host '  Waiting for an active recording in the Electron app to finish...' -ForegroundColor Yellow
        Start-Sleep -Seconds 5
    }
}

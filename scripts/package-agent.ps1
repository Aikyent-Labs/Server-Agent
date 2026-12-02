#Requires -Version 5.1
<#
.SYNOPSIS
    Builds, tests, and packages the CloudOrc agents into a framework-dependent win-x64
    release ZIP with a SHA256 checksum.

.DESCRIPTION
    BUILD-MACHINE SCRIPT ONLY. Requires the .NET SDK on the machine running this script.
    The agents are published framework-dependent: they share ONE machine-wide .NET 10 runtime
    (Windows Desktop Runtime) instead of each carrying its own copy, which made the package
    ~320 MB. The installers put that runtime on the server once - scripts\ensure-dotnet-runtime.ps1,
    shipped in the package root and used by install-agent.ps1 and the Inno Setup installer.

    Produces:
        dist\CloudOrcAgents-win-x64\ControlAgent\    (complete published app)
        dist\CloudOrcAgents-win-x64\WatchdogAgent\   (complete published app)
        dist\CloudOrcAgents-win-x64\ensure-dotnet-runtime.ps1  (installs the shared runtime once)
        dist\CloudOrcAgents-win-x64.zip              (release asset)
        dist\CloudOrcAgents-win-x64.sha256           (release asset)

    Only published application output goes into the ZIP - no source code, no .sln, no
    tests, no docs, no .git, and no obj/bin intermediate files (dotnet publish never
    copies those in the first place).

    Exits non-zero and stops immediately if any verification step fails, so this is safe
    to use as a CI build gate.

.PARAMETER Configuration
    Build/publish configuration. Defaults to "Release".

.PARAMETER OutputRoot
    Directory the packaged output is written to, relative to the repo root unless an
    absolute path is given. Defaults to "dist".

.PARAMETER SkipTests
    Skip "dotnet test" (the GitHub Actions workflow already runs tests as a separate,
    earlier step - this flag avoids running them twice in CI). Local ad-hoc runs of this
    script should leave tests enabled.

.PARAMETER Version
    Overrides the <Version> MSBuild property (normally "0.0.0-dev" from the repo root's
    Directory.Build.props) for both published agents via `dotnet publish -p:Version=...`.
    This is the ONE place that should ever set a real release version on the .NET
    binaries - pass the exact same string used for the installer's /DMyAppVersion= so the
    exe's own FileVersion/ProductVersion, the installer's AppVersion, and the published
    artifact all agree (see docs/INSTALLATION.md). Left empty (the default), the published
    binaries keep Directory.Build.props' placeholder version - correct for local/dev runs.

.EXAMPLE
    .\scripts\package-agent.ps1
    Full local build: restore, build, test, publish both agents, zip, checksum.

.EXAMPLE
    .\scripts\package-agent.ps1 -SkipTests -Version 1.1.0
    Used by CI after tests already ran as a separate workflow step, for a real release
    build - the resulting exes report FileVersion/ProductVersion 1.1.0.
#>

[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$OutputRoot = "dist",
    [switch]$SkipTests,
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"

function Fail {
    param([string]$Message)
    Write-Host "FAIL: $Message" -ForegroundColor Red
    exit 1
}

function Step {
    param([string]$Message)
    Write-Host "`n>>> $Message" -ForegroundColor Cyan
}

# $PSScriptRoot is resolved here (script body), not in a parameter default expression -
# on some PowerShell hosts $PSScriptRoot is not yet populated at parameter-binding time.
$ScriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$RepoRoot = Split-Path -Parent $ScriptRoot

if (-not [System.IO.Path]::IsPathRooted($OutputRoot)) {
    $OutputRoot = Join-Path $RepoRoot $OutputRoot
}

Write-Host "======================================================================" -ForegroundColor Cyan
Write-Host " CloudOrc Windows Agents - Release Packaging (BUILD MACHINE ONLY)" -ForegroundColor Cyan
Write-Host " Repo root:    $RepoRoot"
Write-Host " Output root:  $OutputRoot"
Write-Host " Configuration: $Configuration"
Write-Host "======================================================================" -ForegroundColor Cyan

# ----------------------------------------------------------------------------
# 1. Detect the solution and the two project paths FROM the solution file,
#    rather than assuming a fixed folder layout.
# ----------------------------------------------------------------------------
Step "Detecting solution and project paths"

$solutionPath = Get-ChildItem -Path $RepoRoot -Filter "*.sln" -File | Select-Object -First 1
if (-not $solutionPath) {
    Fail "No .sln file found under '$RepoRoot'."
}
Write-Host "  Solution: $($solutionPath.FullName)"

function Resolve-ProjectPathFromSolution {
    param(
        [Parameter(Mandatory)] [string] $SolutionFile,
        [Parameter(Mandatory)] [string] $ProjectFileName,
        [Parameter(Mandatory)] [string] $RepoRoot
    )

    $solutionText = Get-Content -Raw -Path $SolutionFile
    $pattern = [regex]::Escape($ProjectFileName)
    $match = [regex]::Match($solutionText, "\""([^\""]*$pattern)\""")
    if ($match.Success) {
        $relativePath = $match.Groups[1].Value -replace '\\', [System.IO.Path]::DirectorySeparatorChar
        $fullPath = Join-Path $RepoRoot $relativePath
        if (Test-Path $fullPath) {
            return (Resolve-Path $fullPath).Path
        }
    }

    # Fallback: search the repo tree directly if the .sln parse didn't resolve.
    $found = Get-ChildItem -Path $RepoRoot -Filter $ProjectFileName -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        Select-Object -First 1
    if ($found) {
        return $found.FullName
    }

    return $null
}

$controlAgentProject = Resolve-ProjectPathFromSolution -SolutionFile $solutionPath.FullName -ProjectFileName "CloudOrc.ControlAgent.csproj" -RepoRoot $RepoRoot
$watchdogAgentProject = Resolve-ProjectPathFromSolution -SolutionFile $solutionPath.FullName -ProjectFileName "CloudOrc.WatchdogAgent.csproj" -RepoRoot $RepoRoot

if (-not $controlAgentProject) { Fail "Could not locate CloudOrc.ControlAgent.csproj from the solution or repo tree." }
if (-not $watchdogAgentProject) { Fail "Could not locate CloudOrc.WatchdogAgent.csproj from the solution or repo tree." }

Write-Host "  Control Agent project:  $controlAgentProject"
Write-Host "  Watchdog Agent project: $watchdogAgentProject"

# ----------------------------------------------------------------------------
# 2. Restore, build, (optionally) test
# ----------------------------------------------------------------------------
Step "dotnet restore"
& dotnet restore "$($solutionPath.FullName)"
if ($LASTEXITCODE -ne 0) { Fail "dotnet restore failed (exit code $LASTEXITCODE)." }

Step "dotnet build ($Configuration)"
& dotnet build "$($solutionPath.FullName)" -c $Configuration --no-restore
if ($LASTEXITCODE -ne 0) { Fail "dotnet build failed (exit code $LASTEXITCODE)." }

if (-not $SkipTests) {
    Step "dotnet test"
    & dotnet test "$($solutionPath.FullName)" -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { Fail "dotnet test failed (exit code $LASTEXITCODE) - packaging aborted." }
} else {
    Write-Host "`n>>> Skipping dotnet test (-SkipTests) - assumed to have run as an earlier CI step." -ForegroundColor Yellow
}

# ----------------------------------------------------------------------------
# 3. Clean output root and publish the agents framework-dependent win-x64
# ----------------------------------------------------------------------------
Step "Cleaning output directory"
if (Test-Path $OutputRoot) {
    Remove-Item -Recurse -Force $OutputRoot
}
$packageName = "CloudOrcAgents-win-x64"
$packageRoot = Join-Path $OutputRoot $packageName
$controlAgentOut = Join-Path $packageRoot "ControlAgent"
$watchdogAgentOut = Join-Path $packageRoot "WatchdogAgent"
$backupWorkerOut = Join-Path $packageRoot "BackupWorker"
$updaterOut = Join-Path $packageRoot "Updater"
$trayOut = Join-Path $packageRoot "Tray"
$workspaceUiOut = Join-Path $packageRoot "WorkspaceUI"
$enginesOut = Join-Path $packageRoot "Engines"
New-Item -ItemType Directory -Force -Path $controlAgentOut | Out-Null
New-Item -ItemType Directory -Force -Path $watchdogAgentOut | Out-Null

# -p:Version=... (only passed when -Version was supplied) is the single override point for
# the version baked into both exes' FileVersion/ProductVersion - see the -Version parameter
# doc comment above. Without it, Directory.Build.props' placeholder version applies as-is.
$versionArgs = @()
# Framework-dependent: the apps use the machine's .NET 10 runtime (installed once by
# ensure-dotnet-runtime.ps1), so each app is a few MB instead of ~80-140 MB.
if ($Version) {
    Write-Host "  Overriding <Version> for this build: $Version"
    $versionArgs = @("-p:Version=$Version")
}

Step "dotnet publish Control Agent (win-x64, framework-dependent)"
& dotnet publish "$controlAgentProject" -c $Configuration -r win-x64 --self-contained false -p:PublishSingleFile=false -p:SatelliteResourceLanguages=en @versionArgs -o "$controlAgentOut"
if ($LASTEXITCODE -ne 0) { Fail "Publishing Control Agent failed (exit code $LASTEXITCODE)." }

Step "dotnet publish Watchdog Agent (win-x64, framework-dependent)"
& dotnet publish "$watchdogAgentProject" -c $Configuration -r win-x64 --self-contained false -p:PublishSingleFile=false -p:SatelliteResourceLanguages=en @versionArgs -o "$watchdogAgentOut"
if ($LASTEXITCODE -ne 0) { Fail "Publishing Watchdog Agent failed (exit code $LASTEXITCODE)." }

# CO-DEV-BKP-001: isolated backup worker, signed self-updater, optional tray status app.
$backupWorkerProject = Join-Path $repoRoot "src\CloudOrc.BackupWorker\CloudOrc.BackupWorker.csproj"
$updaterProject = Join-Path $repoRoot "src\CloudOrc.Agent.Updater\CloudOrc.Agent.Updater.csproj"
$trayProject = Join-Path $repoRoot "src\CloudOrc.Agent.Tray\CloudOrc.Agent.Tray.csproj"
$workspaceUiProject = Join-Path $repoRoot "src\CloudOrc.WorkspaceUI\CloudOrc.WorkspaceUI.csproj"

Step "dotnet publish Backup Worker (win-x64, framework-dependent)"
& dotnet publish "$backupWorkerProject" -c $Configuration -r win-x64 --self-contained false -p:PublishSingleFile=false -p:SatelliteResourceLanguages=en @versionArgs -o "$backupWorkerOut"
if ($LASTEXITCODE -ne 0) { Fail "Publishing Backup Worker failed (exit code $LASTEXITCODE)." }

Step "dotnet publish Updater (win-x64, framework-dependent)"
& dotnet publish "$updaterProject" -c $Configuration -r win-x64 --self-contained false -p:PublishSingleFile=false -p:SatelliteResourceLanguages=en @versionArgs -o "$updaterOut"
if ($LASTEXITCODE -ne 0) { Fail "Publishing Updater failed (exit code $LASTEXITCODE)." }

Step "dotnet publish Tray status app (win-x64, framework-dependent)"
& dotnet publish "$trayProject" -c $Configuration -r win-x64 --self-contained false -p:PublishSingleFile=false -p:SatelliteResourceLanguages=en @versionArgs -o "$trayOut"
if ($LASTEXITCODE -ne 0) { Fail "Publishing Tray failed (exit code $LASTEXITCODE)." }

# Remote Workspace floating panel (handoff v1.2): per-user WPF app, supervised by the Watchdog.
Step "dotnet publish Remote Workspace panel (win-x64, framework-dependent)"
& dotnet publish "$workspaceUiProject" -c $Configuration -r win-x64 --self-contained false -p:PublishSingleFile=false -p:SatelliteResourceLanguages=en @versionArgs -o "$workspaceUiOut"
if ($LASTEXITCODE -ne 0) { Fail "Publishing WorkspaceUI failed (exit code $LASTEXITCODE)." }

# Engine binaries are third-party (Kopia / Restic / rclone). They are fetched and SHA-256
# verified by scripts\fetch-engines.ps1 into engines\dist\ (which also writes the
# engines.manifest.json the worker re-verifies before every launch). Without them the agent
# still installs and runs - it just does not advertise the "backup.v1" capability.
$enginesSource = Join-Path $repoRoot "engines\dist"
if (Test-Path (Join-Path $enginesSource "engines.manifest.json")) {
    Step "Copying pinned backup engines"
    New-Item -ItemType Directory -Force -Path $enginesOut | Out-Null
    Copy-Item -Path (Join-Path $enginesSource "*") -Destination $enginesOut -Recurse -Force
} else {
    Write-Host "`n>>> engines\dist\engines.manifest.json not found - packaging WITHOUT backup engines (run scripts\fetch-engines.ps1 first)." -ForegroundColor Yellow
}

# ----------------------------------------------------------------------------
# 4. Verify the published output before packaging it - never trust a zero exit
#    code alone.
# ----------------------------------------------------------------------------
Step "Verifying published output"

$controlAgentExe = Join-Path $controlAgentOut "CloudOrc.ControlAgent.exe"
$watchdogAgentExe = Join-Path $watchdogAgentOut "CloudOrc.WatchdogAgent.exe"

if (-not (Test-Path $controlAgentExe)) { Fail "CloudOrc.ControlAgent.exe not found at '$controlAgentExe'." }
if (-not (Test-Path $watchdogAgentExe)) { Fail "CloudOrc.WatchdogAgent.exe not found at '$watchdogAgentExe'." }
Write-Host "  Control Agent EXE:  OK"
Write-Host "  Watchdog Agent EXE: OK"

foreach ($exe in @(
        (Join-Path $backupWorkerOut "CloudOrc.BackupWorker.exe"),
        (Join-Path $updaterOut "CloudOrc.Agent.Updater.exe"),
        (Join-Path $trayOut "CloudOrc.Agent.Tray.exe"),
        (Join-Path $workspaceUiOut "CloudOrc.WorkspaceUI.exe"))) {
    if (-not (Test-Path $exe)) { Fail "'$exe' was not published." }
}
Write-Host "  Backup Worker / Updater / Tray / WorkspaceUI EXEs: OK"

# Every app must name the shared framework it runs on (runtimeconfig.json) and must NOT carry its
# own runtime copy (that is what made the package ~320 MB).
$appDirs = @(
    @{ Dir = $controlAgentOut; Name = "CloudOrc.ControlAgent"; Framework = "Microsoft.NETCore.App" },
    @{ Dir = $watchdogAgentOut; Name = "CloudOrc.WatchdogAgent"; Framework = "Microsoft.NETCore.App" },
    @{ Dir = $backupWorkerOut; Name = "CloudOrc.BackupWorker"; Framework = "Microsoft.NETCore.App" },
    @{ Dir = $updaterOut; Name = "CloudOrc.Agent.Updater"; Framework = "Microsoft.NETCore.App" },
    @{ Dir = $trayOut; Name = "CloudOrc.Agent.Tray"; Framework = "Microsoft.WindowsDesktop.App" },
    @{ Dir = $workspaceUiOut; Name = "CloudOrc.WorkspaceUI"; Framework = "Microsoft.WindowsDesktop.App" })
foreach ($app in $appDirs) {
    $rc = Join-Path $app.Dir "$($app.Name).runtimeconfig.json"
    if (-not (Test-Path $rc)) { Fail "'$rc' is missing - the app cannot find the shared .NET runtime." }
    $rcText = Get-Content -Raw -Path $rc
    if ($rcText -notmatch [regex]::Escape($app.Framework)) { Fail "'$rc' does not target $($app.Framework)." }
    if ($rcText -notmatch '"version":\s*"10\.') { Fail "'$rc' does not target .NET 10 (ensure-dotnet-runtime.ps1 installs 10.x)." }
    if (Test-Path (Join-Path $app.Dir "coreclr.dll")) { Fail "'$($app.Dir)' contains its own .NET runtime (coreclr.dll) - publish must be framework-dependent." }
}
foreach ($dir in @($controlAgentOut, $watchdogAgentOut)) {
    if (-not (Test-Path (Join-Path $dir "appsettings.json"))) { Fail "'$dir' is missing appsettings.json." }
}
Write-Host "  All apps framework-dependent on .NET 10 (no runtime copies): OK"
Write-Host "  appsettings.json present in both outputs: OK"

# The installers run this once per server to put the shared runtime in place.
Copy-Item -Path (Join-Path $ScriptRoot "ensure-dotnet-runtime.ps1") -Destination (Join-Path $packageRoot "ensure-dotnet-runtime.ps1") -Force
Write-Host "  ensure-dotnet-runtime.ps1 added to the package root: OK"

# ----------------------------------------------------------------------------
# 5. ZIPs + SHA256
#    The agents package is small and changes every release. The third-party backup engines
#    (kopia / rclone, ~2/3 of the bytes) change rarely, so they ship as a SEPARATE asset
#    (CloudOrcEngines-win-x64.zip): install-agent.ps1 downloads them only when the pinned engine
#    versions differ from what the server already has (engines-required.json in the agents
#    package). The Inno Setup installer still bundles the Engines folder as before.
# ----------------------------------------------------------------------------
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

function New-PackageZip {
    param([string]$ZipPath, [string]$BaseDir, [string]$Folder, [string]$ExcludePrefix = "")
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    # Directory.GetFiles returns paths that start with exactly the folder given (no 8.3 / long-name mix-ups).
    $base = $BaseDir.TrimEnd('\') + '\'
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($path in [System.IO.Directory]::GetFiles((Join-Path $base $Folder), '*', [System.IO.SearchOption]::AllDirectories)) {
            if (-not $path.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) { Fail "Unexpected path '$path' outside '$base'." }
            $rel = $path.Substring($base.Length).Replace('\', '/')
            if ($ExcludePrefix -and $rel.StartsWith($ExcludePrefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $path, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {
        $zip.Dispose()
    }
    if (-not (Test-Path $ZipPath) -or (Get-Item $ZipPath).Length -le 0) { Fail "ZIP was not created at '$ZipPath'." }
    Write-Host "  Created: $ZipPath ($([math]::Round((Get-Item $ZipPath).Length / 1MB, 1)) MB)"
}

function New-Checksum {
    param([string]$ZipPath)
    $name = Split-Path $ZipPath -Leaf
    $hash = (Get-FileHash -Algorithm SHA256 -Path $ZipPath).Hash.ToLowerInvariant()
    $checksumPath = [IO.Path]::ChangeExtension($ZipPath, ".sha256")
    # Standard two-space sha256sum format - verifiable with either this repo's
    # install-agent.ps1 or a plain `certutil`/`sha256sum` check.
    "$hash  $name" | Set-Content -Path $checksumPath -NoNewline -Encoding ascii
    if ([string]::IsNullOrWhiteSpace((Get-Content -Raw -Path $checksumPath))) { Fail "Checksum file at '$checksumPath' is empty." }
    Write-Host "  Created: $checksumPath"
    Write-Host "  SHA256:  $hash"
}

$hasEngines = Test-Path (Join-Path $enginesOut "engines.manifest.json")
if ($hasEngines) {
    # Tells install-agent.ps1 which engine set this release needs (compared with the installed one).
    Copy-Item -Path (Join-Path $enginesOut "engines.manifest.json") -Destination (Join-Path $packageRoot "engines-required.json") -Force
}

Step "Creating release ZIP (agents, without the backup engines)"
$zipPath = Join-Path $OutputRoot "$packageName.zip"
New-PackageZip -ZipPath $zipPath -BaseDir $OutputRoot -Folder $packageName -ExcludePrefix "$packageName/Engines/"
New-Checksum -ZipPath $zipPath

if ($hasEngines) {
    Step "Creating backup engines ZIP (downloaded by install-agent.ps1 only when the engines change)"
    $enginesZip = Join-Path $OutputRoot "CloudOrcEngines-win-x64.zip"
    New-PackageZip -ZipPath $enginesZip -BaseDir $packageRoot -Folder "Engines"
    New-Checksum -ZipPath $enginesZip
}

Write-Host "`n======================================================================" -ForegroundColor Green
Write-Host " Packaging succeeded." -ForegroundColor Green
Write-Host " ZIP:      $zipPath"
Write-Host " Checksum: $checksumPath"
Write-Host "======================================================================" -ForegroundColor Green

exit 0

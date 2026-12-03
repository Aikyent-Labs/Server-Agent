#Requires -Version 5.1
<#
.SYNOPSIS
    Installs (or upgrades) CloudOrc Control Agent + Watchdog Agent as Windows Services on
    a Windows Server, from a release package downloaded over HTTPS.

.DESCRIPTION
    TARGET-SERVER SCRIPT. Requires ONLY Windows + PowerShell 5.1+ (built into every
    supported Windows Server version) - no .NET SDK, no Git, no Visual Studio, no VS Code,
    no Node.js, no Docker, and no source code are required on this machine.
    The agents share ONE machine-wide .NET 10 runtime (Windows Desktop Runtime). If it is not
    installed yet, this script installs it once (ensure-dotnet-runtime.ps1 from the package:
    Microsoft download, Microsoft signature checked) BEFORE anything installed is touched.

    Downloads a release ZIP + its .sha256 checksum over HTTPS, verifies the checksum
    BEFORE extracting anything, then installs/updates both agents as Windows Services:

        CloudOrcControlAgent   -> C:\Program Files\CloudOrc\Agents\ControlAgent\
        CloudOrcWatchdogAgent  -> C:\Program Files\CloudOrc\Agents\WatchdogAgent\

    Runtime data (logs, command queue, results) always lives under
    C:\ProgramData\CloudOrc\... - this script never touches that location except to
    leave it alone; both agents create/manage it themselves on first run.

    Idempotent: running this script again (e.g. to install a newer -Version) updates the
    existing services and files in place - it does not create duplicate services, and it
    preserves each agent's existing appsettings.json / appsettings.Development.json
    (a literal file-level preserve, not a smart config merge - see docs/INSTALLATION.md).

.PARAMETER ReleaseUrl
    Direct HTTPS URL to the release ZIP asset. Use this for local/dev testing (e.g. an
    internal file share, a pre-signed private-release asset URL, or a locally-hosted
    test HTTP server) or any source other than a public GitHub Release download URL.
    Required unless -Version/-RepositoryOwner/-RepositoryName are all supplied instead.

.PARAMETER ChecksumUrl
    Direct HTTPS URL to the matching .sha256 file. Required together with -ReleaseUrl.

.PARAMETER Version
    Release tag, e.g. "v1.0.0". Combined with -RepositoryOwner/-RepositoryName to
    construct the standard GitHub Release download URLs. Ignored if -ReleaseUrl is given.

.PARAMETER RepositoryOwner
    GitHub organization/user that owns the repository, e.g. "your-org". Never hardcode a
    real value into this script - always pass it explicitly.

.PARAMETER RepositoryName
    GitHub repository name, e.g. "CloudOrcAgent".

.PARAMETER GitHubToken
    Optional. Required ONLY when downloading a release asset from a PRIVATE GitHub
    repository via -Version/-RepositoryOwner/-RepositoryName (a plain browser_download_url
    is not fetchable unauthenticated for a private repo - see docs/INSTALLATION.md,
    section "Private GitHub repository limitations"). Pass this as a runtime parameter
    (e.g. from a secret store, a CI secret, or an interactive prompt) - never hardcode a
    token into this file, a wrapper script, or source control. When set, this script uses
    the GitHub REST API asset-download flow instead of a plain HTTPS GET.

.PARAMETER InstallRoot
    Base directory both agents are installed under. Defaults to
    "C:\Program Files\CloudOrc\Agents" per the standard layout.

.PARAMETER DotnetRuntimeInstaller
    Optional. Path to a .NET 10 Windows Desktop Runtime installer already on this server
    (windowsdesktop-runtime-10.x-win-x64.exe), for servers that cannot reach Microsoft's download.
    Only needed when the runtime is not installed yet.

.PARAMETER SkipHealthCheck
    Skip the post-install health check (the install still succeeds/fails on its own
    steps regardless).

.EXAMPLE
    .\install-agent.ps1 -Version v1.0.0 -RepositoryOwner "your-org" -RepositoryName "CloudOrcAgent"
    Standard installation/upgrade from a public (or already-authenticated) GitHub Release.

.EXAMPLE
    .\install-agent.ps1 -ReleaseUrl "https://internal-mirror.example/CloudOrcAgents-win-x64.zip" -ChecksumUrl "https://internal-mirror.example/CloudOrcAgents-win-x64.sha256"
    Install from an internal mirror / pre-authorized URL - no GitHub involved at all.

.EXAMPLE
    .\install-agent.ps1 -Version v1.0.0 -RepositoryOwner "your-org" -RepositoryName "CloudOrcAgent" -GitHubToken $env:CLOUDORC_INSTALL_TOKEN
    Install from a PRIVATE GitHub repository release, authenticating via a token supplied
    at runtime (never stored in this script).
#>

[CmdletBinding()]
param(
    [string]$ReleaseUrl = "",
    [string]$ChecksumUrl = "",
    [string]$Version = "",
    [string]$RepositoryOwner = "",
    [string]$RepositoryName = "",
    [string]$GitHubToken = "",
    [string]$InstallRoot = "C:\Program Files\CloudOrc\Agents",
    # Local package (e.g. copied over by an existing agent or a file share). The checksum is
    # still verified before anything is extracted.
    [string]$PackagePath = "",
    [string]$ChecksumPath = "",
    # One-time ENR- enrollment token (CO-DEV-BKP-001 section 4). When given, the agent is
    # (re-)enrolled after the files are deployed and before the services start, so an upgraded
    # agent receives its device key binding, command-signing key and mTLS certificate.
    [string]$EnrollToken = "",
    # Offline servers: a .NET 10 Windows Desktop Runtime installer already on this machine.
    [string]$DotnetRuntimeInstaller = "",
    [switch]$SkipHealthCheck
)

$ErrorActionPreference = "Stop"
# Windows PowerShell 5.1 redraws the progress bar for every downloaded / extracted block, which makes
# a 68 MB download take ~3 minutes instead of ~2 seconds (measured). No progress bars = fast install.
$ProgressPreference = "SilentlyContinue"
# PowerShell variable names are case-insensitive: $checksumPath (the download target, below) would
# overwrite the -ChecksumPath parameter, so the local-package parameters are copied first.
$localPackageSource = if ($PackagePath) { [IO.Path]::GetFullPath($PackagePath) } else { "" }
$localChecksumSource = if ($ChecksumPath) { [IO.Path]::GetFullPath($ChecksumPath) } else { "" }
if ($DotnetRuntimeInstaller) { $DotnetRuntimeInstaller = [IO.Path]::GetFullPath($DotnetRuntimeInstaller) }
# Never stand inside an install folder: a shell whose current folder is e.g. ...\Agents\ControlAgent keeps
# that folder in use and Windows refuses to replace it ("Cannot remove the item ... because it is in use").
Set-Location -Path $env:SystemRoot
$PackageAssetName = "CloudOrcAgents-win-x64.zip"
$ChecksumAssetName = "CloudOrcAgents-win-x64.sha256"
$EnginesAssetName = "CloudOrcEngines-win-x64.zip"
$EnginesChecksumAssetName = "CloudOrcEngines-win-x64.sha256"
$ControlAgentServiceName = "CloudOrcControlAgent"
$WatchdogServiceName = "CloudOrcWatchdogAgent"

function Fail {
    param([string]$Message)
    Write-Host "`nFAIL: $Message" -ForegroundColor Red
    exit 1
}

function Step {
    param([string]$Message)
    Write-Host "`n>>> $Message" -ForegroundColor Cyan
}

Write-Host "======================================================================" -ForegroundColor Cyan
Write-Host " CloudOrc Windows Agents - Installer" -ForegroundColor Cyan
Write-Host "======================================================================" -ForegroundColor Cyan

# ----------------------------------------------------------------------------
# 1. Preconditions: Administrator + Windows x64
# ----------------------------------------------------------------------------
Step "Verifying prerequisites"

$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail "This script must be run from an elevated (Administrator) PowerShell session."
}
Write-Host "  Administrator privileges: OK"

if ($env:OS -ne "Windows_NT") {
    Fail "This installer only supports Windows."
}
if (-not [Environment]::Is64BitOperatingSystem) {
    Fail "This installer requires a 64-bit (x64) Windows Server - the release package is win-x64 only."
}
Write-Host "  Windows x64: OK ($([Environment]::OSVersion.VersionString))"

# ----------------------------------------------------------------------------
# 2. Resolve download URLs
# ----------------------------------------------------------------------------
Step "Resolving release download URLs"

$usingGitHubApi = $false
$githubAssetIds = $null

if ($PackagePath -and $ChecksumPath) {
    Write-Host "  Using local -PackagePath / -ChecksumPath."
} elseif ($ReleaseUrl -and $ChecksumUrl) {
    Write-Host "  Using explicit -ReleaseUrl / -ChecksumUrl."
} elseif ($Version -and $RepositoryOwner -and $RepositoryName) {
    $ReleaseUrl = "https://github.com/$RepositoryOwner/$RepositoryName/releases/download/$Version/$PackageAssetName"
    $ChecksumUrl = "https://github.com/$RepositoryOwner/$RepositoryName/releases/download/$Version/$ChecksumAssetName"
    Write-Host "  Constructed from -Version/-RepositoryOwner/-RepositoryName:"
    Write-Host "    Release:  $ReleaseUrl"
    Write-Host "    Checksum: $ChecksumUrl"

    if ($GitHubToken) {
        $usingGitHubApi = $true
        Write-Host "  -GitHubToken supplied - will use the authenticated GitHub API asset-download flow (required for a private repository)."
    } else {
        Write-Host "  No -GitHubToken supplied. This will only work if the repository is PUBLIC or the" -ForegroundColor Yellow
        Write-Host "  download URL is otherwise reachable unauthenticated. See docs/INSTALLATION.md," -ForegroundColor Yellow
        Write-Host "  section 'Private GitHub repository limitations', if this repository is private." -ForegroundColor Yellow
    }
} else {
    Fail "Provide (-PackagePath AND -ChecksumPath), (-ReleaseUrl AND -ChecksumUrl), or all of (-Version AND -RepositoryOwner AND -RepositoryName)."
}

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# ----------------------------------------------------------------------------
# 3. Download release + checksum
# ----------------------------------------------------------------------------
$workDir = Join-Path $env:TEMP "CloudOrcAgent-install-$([Guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Force -Path $workDir | Out-Null
$zipPath = Join-Path $workDir $PackageAssetName
$checksumPath = Join-Path $workDir $ChecksumAssetName

function Get-GitHubReleaseAsset {
    <#
        Downloads a named asset from a (possibly private) GitHub Release using the REST
        API asset-download flow, which is the only mechanism that works for a private
        repository - a plain browser_download_url 404s without a browser session cookie.
        Requires an Authorization header; the token is passed in at runtime by the caller
        and is never written to disk or logged here.
    #>
    param(
        [Parameter(Mandatory)] [string]$Owner,
        [Parameter(Mandatory)] [string]$Repo,
        [Parameter(Mandatory)] [string]$Tag,
        [Parameter(Mandatory)] [string]$AssetName,
        [Parameter(Mandatory)] [string]$Token,
        [Parameter(Mandatory)] [string]$OutFile
    )

    $apiHeaders = @{
        Authorization = "Bearer $Token"
        Accept        = "application/vnd.github+json"
        "User-Agent"  = "CloudOrcAgent-Installer"
    }
    $releaseInfo = Invoke-RestMethod -Uri "https://api.github.com/repos/$Owner/$Repo/releases/tags/$Tag" -Headers $apiHeaders -UseBasicParsing
    $asset = $releaseInfo.assets | Where-Object { $_.name -eq $AssetName } | Select-Object -First 1
    if (-not $asset) {
        throw "Asset '$AssetName' was not found on release '$Tag' of $Owner/$Repo."
    }

    $downloadHeaders = @{
        Authorization = "Bearer $Token"
        Accept        = "application/octet-stream"
        "User-Agent"  = "CloudOrcAgent-Installer"
    }
    Invoke-WebRequest -Uri $asset.url -Headers $downloadHeaders -OutFile $OutFile -UseBasicParsing
}

Step "Downloading release package"
try {
    if ($localPackageSource -and $localChecksumSource) {
        Copy-Item -LiteralPath $localPackageSource -Destination $zipPath -Force
        Copy-Item -LiteralPath $localChecksumSource -Destination $checksumPath -Force
    } elseif ($usingGitHubApi) {
        Get-GitHubReleaseAsset -Owner $RepositoryOwner -Repo $RepositoryName -Tag $Version -AssetName $PackageAssetName -Token $GitHubToken -OutFile $zipPath
        Get-GitHubReleaseAsset -Owner $RepositoryOwner -Repo $RepositoryName -Tag $Version -AssetName $ChecksumAssetName -Token $GitHubToken -OutFile $checksumPath
    } else {
        Invoke-WebRequest -Uri $ReleaseUrl -OutFile $zipPath -UseBasicParsing
        Invoke-WebRequest -Uri $ChecksumUrl -OutFile $checksumPath -UseBasicParsing
    }
} catch {
    Fail "Download failed: $($_.Exception.Message)`nIf this is a private GitHub repository, see docs/INSTALLATION.md 'Private GitHub repository limitations' and pass -GitHubToken, or supply -ReleaseUrl/-ChecksumUrl pointing at an already-authorized source."
}

if (-not (Test-Path $zipPath) -or (Get-Item $zipPath).Length -eq 0) {
    Fail "Downloaded release package is missing or empty."
}
if (-not (Test-Path $checksumPath) -or (Get-Item $checksumPath).Length -eq 0) {
    Fail "Downloaded checksum file is missing or empty."
}
Write-Host "  Downloaded: $zipPath ($([math]::Round((Get-Item $zipPath).Length / 1MB, 1)) MB)"

# ----------------------------------------------------------------------------
# 4. Verify SHA256 BEFORE extracting anything
# ----------------------------------------------------------------------------
Step "Verifying SHA256 checksum"

$checksumContent = (Get-Content -Raw -Path $checksumPath).Trim()
$expectedHash = ($checksumContent -split '\s+')[0].ToLowerInvariant()
if ([string]::IsNullOrWhiteSpace($expectedHash) -or $expectedHash.Length -ne 64) {
    Fail "Checksum file content is not a recognizable SHA256 hash: '$checksumContent'"
}

$actualHash = (Get-FileHash -Algorithm SHA256 -Path $zipPath).Hash.ToLowerInvariant()

if ($actualHash -ne $expectedHash) {
    Fail "SHA256 MISMATCH - downloaded package does not match the published checksum.`n  Expected: $expectedHash`n  Actual:   $actualHash`nRefusing to install a package that fails integrity verification."
}
Write-Host "  SHA256 verified: $actualHash"

# ----------------------------------------------------------------------------
# 5. Extract to a temporary directory (never directly into the install path)
# ----------------------------------------------------------------------------
Step "Extracting package"
$extractDir = Join-Path $workDir "extracted"
# .NET's ZipFile is ~7x faster than Expand-Archive on Windows PowerShell 5.1 (measured 3 s vs 20 s).
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $extractDir)

$extractedControlAgent = Join-Path $extractDir "CloudOrcAgents-win-x64\ControlAgent"
$extractedWatchdogAgent = Join-Path $extractDir "CloudOrcAgents-win-x64\WatchdogAgent"

if (-not (Test-Path (Join-Path $extractedControlAgent "CloudOrc.ControlAgent.exe"))) {
    Fail "Extracted package does not contain CloudOrc.ControlAgent.exe at the expected path."
}
if (-not (Test-Path (Join-Path $extractedWatchdogAgent "CloudOrc.WatchdogAgent.exe"))) {
    Fail "Extracted package does not contain CloudOrc.WatchdogAgent.exe at the expected path."
}
Write-Host "  Extracted and verified package layout: OK"

# ----------------------------------------------------------------------------
# 5b. Shared .NET 10 runtime - installed once per server, BEFORE anything installed is touched
#     (the agents no longer carry their own runtime copy). A failure here leaves the running
#     agent exactly as it was.
# ----------------------------------------------------------------------------
Step "Ensuring the .NET 10 runtime"
$ensureRuntime = Join-Path $extractDir "CloudOrcAgents-win-x64\ensure-dotnet-runtime.ps1"
if (Test-Path $ensureRuntime) {
    $runtimeArgs = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $ensureRuntime)
    if ($DotnetRuntimeInstaller) { $runtimeArgs += @("-InstallerPath", $DotnetRuntimeInstaller) }
    & powershell.exe @runtimeArgs
    if ($LASTEXITCODE -ne 0) {
        Fail "The .NET 10 runtime could not be installed (see above). Nothing was changed - the current agent keeps running."
    }
} else {
    # Older (self-contained) package: it carries its own runtime.
    Write-Host "  Package carries its own runtime - nothing to install."
}

# ----------------------------------------------------------------------------
# 5c. Backup engines (kopia / rclone) - a separate, rarely changing download. Fetched only when the
#     engine set this release needs (engines-required.json) differs from the installed one, so a
#     normal upgrade does not re-download ~48 MB. Done BEFORE anything installed is touched; a failed
#     engines download only keeps the engines already installed (the agent itself still upgrades).
# ----------------------------------------------------------------------------
$enginesDeploySource = $null
$packagedEngines = Join-Path $extractDir "CloudOrcAgents-win-x64\Engines"
$requiredEngines = Join-Path $extractDir "CloudOrcAgents-win-x64\engines-required.json"
$installedEngines = Join-Path $InstallRoot "Engines\engines.manifest.json"
if (Test-Path $packagedEngines) {
    $enginesDeploySource = $packagedEngines # older package: engines inside the agents ZIP
} elseif (Test-Path $requiredEngines) {
    Step "Checking backup engines"
    $needHash = (Get-FileHash -Algorithm SHA256 -Path $requiredEngines).Hash
    $haveHash = if (Test-Path $installedEngines) { (Get-FileHash -Algorithm SHA256 -Path $installedEngines).Hash } else { "" }
    if ($needHash -eq $haveHash) {
        Write-Host "  Backup engines are up to date - nothing to download."
    } else {
        try {
            $enginesZip = Join-Path $workDir $EnginesAssetName
            $enginesSha = Join-Path $workDir $EnginesChecksumAssetName
            if ($localPackageSource) {
                $dir = Split-Path -Parent $localPackageSource
                Copy-Item -LiteralPath (Join-Path $dir $EnginesAssetName) -Destination $enginesZip -Force
                Copy-Item -LiteralPath (Join-Path $dir $EnginesChecksumAssetName) -Destination $enginesSha -Force
            } elseif ($usingGitHubApi) {
                Get-GitHubReleaseAsset -Owner $RepositoryOwner -Repo $RepositoryName -Tag $Version -AssetName $EnginesAssetName -Token $GitHubToken -OutFile $enginesZip
                Get-GitHubReleaseAsset -Owner $RepositoryOwner -Repo $RepositoryName -Tag $Version -AssetName $EnginesChecksumAssetName -Token $GitHubToken -OutFile $enginesSha
            } else {
                # Same release folder as the agents package.
                $base = $ReleaseUrl.Substring(0, $ReleaseUrl.LastIndexOf('/') + 1)
                Invoke-WebRequest -Uri ($base + $EnginesAssetName) -OutFile $enginesZip -UseBasicParsing
                Invoke-WebRequest -Uri ($base + $EnginesChecksumAssetName) -OutFile $enginesSha -UseBasicParsing
            }
            $want = ((Get-Content -Raw -Path $enginesSha).Trim() -split '\s+')[0].ToLowerInvariant()
            $got = (Get-FileHash -Algorithm SHA256 -Path $enginesZip).Hash.ToLowerInvariant()
            if ($want -ne $got) { throw "SHA256 mismatch for $EnginesAssetName (expected $want, got $got)" }
            $enginesExtract = Join-Path $workDir "engines"
            [System.IO.Compression.ZipFile]::ExtractToDirectory($enginesZip, $enginesExtract)
            $enginesDeploySource = Join-Path $enginesExtract "Engines"
            Write-Host "  Downloaded backup engines ($([math]::Round((Get-Item $enginesZip).Length / 1MB, 1)) MB), SHA256 verified."
        } catch {
            Write-Host "  WARNING: backup engines could not be downloaded ($($_.Exception.Message)). The engines already installed are kept." -ForegroundColor Yellow
        }
    }
}

# ----------------------------------------------------------------------------
# 6. Install directories
# ----------------------------------------------------------------------------
$controlAgentInstallDir = Join-Path $InstallRoot "ControlAgent"
$watchdogAgentInstallDir = Join-Path $InstallRoot "WatchdogAgent"

function Test-ServiceExists {
    param([string]$Name)
    return $null -ne (Get-Service -Name $Name -ErrorAction SilentlyContinue)
}

$isUpgrade = (Test-Path $controlAgentInstallDir) -or (Test-ServiceExists $ControlAgentServiceName)
Write-Host "`n>>> $(if ($isUpgrade) { 'Upgrading existing installation' } else { 'Fresh installation' })" -ForegroundColor Cyan

# ----------------------------------------------------------------------------
# 6b. Enrollment (optional) - done with the NEW agent binary from the extracted package BEFORE
#     anything installed is touched, so a failed enrollment can never leave a server with its
#     services stopped. The existing appsettings.json is used so the same data directory is hit.
# ----------------------------------------------------------------------------
if ($EnrollToken) {
    Step "Enrolling the agent (one-time token)"
    $existingConfig = Join-Path $controlAgentInstallDir "appsettings.json"
    if (Test-Path $existingConfig) { Copy-Item $existingConfig (Join-Path $extractedControlAgent "appsettings.json") -Force }
    & (Join-Path $extractedControlAgent "CloudOrc.ControlAgent.exe") enroll --token $EnrollToken
    $enrollExit = $LASTEXITCODE
    if ($enrollExit -ne 0) {
        if ($isUpgrade) {
            Write-Host "  WARNING: enrollment failed (exit code $enrollExit). Continuing the upgrade with the EXISTING enrollment." -ForegroundColor Yellow
        } else {
            Fail "Enrollment failed (exit code $enrollExit). Nothing was installed."
        }
    } else {
        Write-Host "  Enrollment succeeded."
    }
}

# Everything from here on runs inside try/finally: whatever fails, the services are started
# again at the end so the server never stays without its agent.
$servicesShouldRun = $true
try {

# ----------------------------------------------------------------------------
# 7. Stop existing services (Watchdog first, so it doesn't react to the
#    Control Agent stopping intentionally), if present
# ----------------------------------------------------------------------------
Step "Stopping existing services (if present)"
foreach ($svc in @($WatchdogServiceName, $ControlAgentServiceName)) {
    if (Test-ServiceExists $svc) {
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        Write-Host "  Stopped '$svc'."
    } else {
        Write-Host "  '$svc' not installed yet - nothing to stop."
    }
}
Start-Sleep -Seconds 2

# A stopped service's process can take a while to exit, and the Tray / Backup Worker / Updater /
# panel run from the same install folder - any of them keeps a DLL locked and the folder cannot be
# replaced ("Access to the path 'CloudOrc.Agent.Contracts.dll' is denied"). Wait for them to exit,
# then close what is still running from the install folder (the Watch restarts the panel).
function Get-ProcessesInInstallRoot {
    $rootPrefix = (Join-Path $InstallRoot "").ToLowerInvariant()
    Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $p = $null
        try { $p = $_.Path } catch { }
        $p -and $p.ToLowerInvariant().StartsWith($rootPrefix)
    }
}
$deadline = (Get-Date).AddSeconds(30)
while ((Get-ProcessesInInstallRoot | Where-Object { $_.Name -in @("CloudOrc.ControlAgent", "CloudOrc.WatchdogAgent") }) -and (Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
}
foreach ($proc in @(Get-ProcessesInInstallRoot)) {
    Write-Host "  Closing $($proc.Name) (pid $($proc.Id), session $($proc.SessionId)) so its files can be replaced."
    try { Stop-Process -Id $proc.Id -Force -ErrorAction Stop } catch { Write-Host "  Could not close pid $($proc.Id): $($_.Exception.Message)" -ForegroundColor Yellow }
}
Start-Sleep -Seconds 2

# ----------------------------------------------------------------------------
# 8. Preserve existing configuration (literal file preserve, not a merge),
#    then deploy the new application files
# ----------------------------------------------------------------------------
Step "Deploying application files"

function Backup-ExistingConfig {
    param([string]$InstallDir)
    $preserved = @{}
    foreach ($configFile in @("appsettings.json", "appsettings.Development.json")) {
        $path = Join-Path $InstallDir $configFile
        if (Test-Path $path) {
            $preserved[$configFile] = Get-Content -Raw -Path $path
        }
    }
    return $preserved
}

function Deploy-Agent {
    param(
        [string]$Name,
        [string]$SourceDir,
        [string]$TargetDir
    )
    $preservedConfig = Backup-ExistingConfig -InstallDir $TargetDir

    if (Test-Path $TargetDir) {
        # Empty the folder instead of deleting it: the folder itself stays, so another window whose current
        # folder is this install folder (a PowerShell / Explorer opened there) no longer blocks the upgrade.
        # Retry: a file can stay locked for a moment after its process exits (or while antivirus scans it).
        for ($attempt = 1; ; $attempt++) {
            try { Get-ChildItem -LiteralPath $TargetDir -Force | Remove-Item -Recurse -Force -ErrorAction Stop; break }
            catch {
                if ($attempt -ge 10) { throw }
                Start-Sleep -Seconds 2
            }
        }
    }
    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
    Copy-Item -Path (Join-Path $SourceDir "*") -Destination $TargetDir -Recurse -Force

    foreach ($configFile in $preservedConfig.Keys) {
        $path = Join-Path $TargetDir $configFile
        Set-Content -Path $path -Value $preservedConfig[$configFile] -NoNewline
        Write-Host "  Preserved existing $configFile for $Name."
    }

    Write-Host "  Deployed $Name to $TargetDir"
}

New-Item -ItemType Directory -Force -Path $InstallRoot | Out-Null
Deploy-Agent -Name "Control Agent" -SourceDir $extractedControlAgent -TargetDir $controlAgentInstallDir
Deploy-Agent -Name "Watchdog Agent" -SourceDir $extractedWatchdogAgent -TargetDir $watchdogAgentInstallDir

# Backup components (CO-DEV-BKP-001): the Backup Worker, signed-update Updater, Tray status app
# and the pinned backup engines live next to ControlAgent - the agent resolves them relative to
# its own install root. Optional so older packages without them still install.
foreach ($component in @("BackupWorker", "Updater", "Tray")) {
    $componentSource = Join-Path $extractDir "CloudOrcAgents-win-x64\$component"
    if (Test-Path $componentSource) {
        Deploy-Agent -Name $component -SourceDir $componentSource -TargetDir (Join-Path $InstallRoot $component)
    } else {
        Write-Host "  Package has no $component - skipped." -ForegroundColor Yellow
    }
}
# Engines: replaced only when a new engine set was downloaded (or came inside an older package).
if ($enginesDeploySource -and (Test-Path $enginesDeploySource)) {
    Deploy-Agent -Name "Engines" -SourceDir $enginesDeploySource -TargetDir (Join-Path $InstallRoot "Engines")
}
# Remote Workspace panel (WorkspaceUI), same layout and Run entry as the Inno Setup installer:
# {InstallRoot}\WorkspaceUI\CloudOrc.WorkspaceUI.exe. The Watch starts it in every user session
# (including RemoteApp/seamless sessions); the HKLM Run entry also opens it at desktop sign-in.
# Running panels are closed first so their files are not locked; the Watch restarts them.
$workspaceUiSource = Join-Path $extractDir "CloudOrcAgents-win-x64\WorkspaceUI"
if (Test-Path $workspaceUiSource) {
    Get-Process -Name "CloudOrc.WorkspaceUI" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    $workspaceUiDir = Join-Path $InstallRoot "WorkspaceUI"
    Deploy-Agent -Name "WorkspaceUI" -SourceDir $workspaceUiSource -TargetDir $workspaceUiDir
    $runKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"
    Set-ItemProperty -Path $runKey -Name "CloudOrcWorkspaceUI" -Value ('"' + (Join-Path $workspaceUiDir "CloudOrc.WorkspaceUI.exe") + '"')
    Write-Host "  Registered the Remote Workspace panel to start at sign-in."
} else {
    Write-Host "  Package has no WorkspaceUI - skipped." -ForegroundColor Yellow
}

if (-not (Test-Path (Join-Path $InstallRoot "Engines\engines.manifest.json"))) {
    Write-Host "  WARNING: no backup engines installed - this agent will not advertise backup.v1." -ForegroundColor Yellow
}

# ----------------------------------------------------------------------------
# 9. Create or update Windows Services (idempotent - never duplicates)
# ----------------------------------------------------------------------------
Step "Creating/updating Windows Services"

function Install-OrUpdateService {
    param(
        [string]$Name,
        [string]$DisplayName,
        [string]$Description,
        [string]$ExePath
    )

    if (-not (Test-ServiceExists $Name)) {
        & sc.exe create $Name binPath= "`"$ExePath`"" DisplayName= "$DisplayName" start= auto | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed for '$Name' (exit code $LASTEXITCODE)." }
        Write-Host "  Created service '$Name'."
    } else {
        & sc.exe config $Name binPath= "`"$ExePath`"" start= auto | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed for '$Name' (exit code $LASTEXITCODE)." }
        Write-Host "  Updated existing service '$Name' (no duplicate created)."
    }

    & sc.exe description $Name "$Description" | Out-Null

    # Failure recovery: restart automatically if the process itself exits/crashes.
    # This is a Windows-Service-level "the process is gone" safety net; it is
    # complementary to (not a replacement for) the Watchdog Agent's own health-check-based
    # recovery logic, which detects an unresponsive-but-still-running Control Agent - a
    # case OS-level failure actions cannot see.
    & sc.exe failure $Name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
    Write-Host "  Configured automatic startup + failure recovery for '$Name'."
}

Install-OrUpdateService -Name $ControlAgentServiceName -DisplayName "CloudOrc Control Agent" `
    -Description "Generic local PowerShell execution engine for CloudOrc." `
    -ExePath (Join-Path $controlAgentInstallDir "CloudOrc.ControlAgent.exe")

Install-OrUpdateService -Name $WatchdogServiceName -DisplayName "CloudOrc Watchdog Agent" `
    -Description "Monitors and recovers the CloudOrc Control Agent." `
    -ExePath (Join-Path $watchdogAgentInstallDir "CloudOrc.WatchdogAgent.exe")

# ----------------------------------------------------------------------------
# 10. Start services (Control Agent first, then Watchdog)
# ----------------------------------------------------------------------------
}
catch {
    Write-Host "`nERROR during deploy: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "  The services are restarted below so the agent comes back." -ForegroundColor Yellow
}
finally {
    Step "Starting services"
    foreach ($svc in @($ControlAgentServiceName, $WatchdogServiceName)) {
        if (Test-ServiceExists $svc) {
            try { Start-Service -Name $svc -ErrorAction Stop } catch { Write-Host "  Could not start '$svc': $($_.Exception.Message)" -ForegroundColor Red }
            Start-Sleep -Seconds 2
        }
    }
}

# ----------------------------------------------------------------------------
# 11. Verify + basic health check
# ----------------------------------------------------------------------------
Step "Verifying services"

$controlAgentStatus = (Get-Service -Name $ControlAgentServiceName).Status
$watchdogStatus = (Get-Service -Name $WatchdogServiceName).Status

Write-Host "  $ControlAgentServiceName : $controlAgentStatus"
Write-Host "  $WatchdogServiceName : $watchdogStatus"

$installOk = ($controlAgentStatus -eq "Running") -and ($watchdogStatus -eq "Running")
if (-not $installOk) {
    Fail "One or both services failed to reach the Running state. Check C:\ProgramData\CloudOrc\ControlAgent\logs\ and C:\ProgramData\CloudOrc\WatchdogAgent\logs\ for the reason, or run scripts\health-check.ps1."
}

if (-not $SkipHealthCheck) {
    Step "Running basic health check"
    $scriptRootForHealthCheck = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $localHealthCheck = Join-Path $scriptRootForHealthCheck "health-check.ps1"
    if (Test-Path $localHealthCheck) {
        & $localHealthCheck
    } else {
        Write-Host "  scripts\health-check.ps1 not found alongside this script - skipping the detailed check." -ForegroundColor Yellow
        Write-Host "  (Service status above already confirms both agents are Running.)"
    }
}

# ----------------------------------------------------------------------------
# 12. Cleanup + summary
# ----------------------------------------------------------------------------
Remove-Item -Recurse -Force $workDir -ErrorAction SilentlyContinue

Write-Host "`n======================================================================" -ForegroundColor Green
Write-Host " Installation summary" -ForegroundColor Green
Write-Host "======================================================================" -ForegroundColor Green
Write-Host " Mode:                 $(if ($isUpgrade) { 'Upgrade' } else { 'Fresh install' })"
Write-Host " Control Agent path:   $controlAgentInstallDir"
Write-Host " Watchdog Agent path:  $watchdogAgentInstallDir"
Write-Host " Control Agent service: $controlAgentStatus"
Write-Host " Watchdog Agent service: $watchdogStatus"
Write-Host " Data/logs:            C:\ProgramData\CloudOrc\ControlAgent\ and \WatchdogAgent\"
Write-Host " Next steps:           review appsettings.json in each install path for"
Write-Host "                       AgentId/ServerId/BackendConnection.Url before"
Write-Host "                       connecting to a real backend - see docs\DEPLOYMENT.md"
Write-Host "======================================================================" -ForegroundColor Green

exit 0

[CmdletBinding()]
param(
    [string]$DevPath = "D:\inetpub\ExchangeAdminWebDev",
    [string]$ProdPath = "D:\inetpub\ExchangeAdminWeb",
    [string]$ProdAppPoolName = "ExchangeAdminWeb",
    [string]$ProdPathBase = "/ExchangeAdminWeb",
    [string]$ProdPublicBaseUrl,
    [string]$BackupRoot,
    [int]$BackupRetention = 3,
    [switch]$Apply,
    [switch]$IUnderstandThisOverwritesProd,
    [switch]$CopyAppSettings
)

$ErrorActionPreference = "Stop"

# Shared SQLite config-DB backup / integrity helpers (SqliteConfigStore-Plan Phase D). The
# config database itself is SHARED by dev and prod and is never copied by promotion
# (SharedConfigDb-Plan, decision 2026-09-04) - this script backs it up and otherwise leaves it.
# The backup and the job check run the app's db mode from the dev publish folder - the build
# being promoted - through the .NET host in Program Files (docs/ConfigDbToolInApp-Plan.md).
Import-Module (Join-Path $PSScriptRoot 'SqliteConfigBackup.psm1') -Force

# Shared warning about active bulk jobs before an app-pool recycle (BulkJobRunner-Plan).
Import-Module (Join-Path $PSScriptRoot 'JobStateWarning.psm1') -Force
# A38: Start-AppPoolVerified - IIS accepting a start request is not the pool running.
# aud-a38b: Stop-AppPoolVerified - and accepting a stop request is not the pool stopped.
# aud-a38c: Assert-AppPoolServesPath - and a stopped pool is not necessarily the one serving prod.
Import-Module (Join-Path $PSScriptRoot 'AppPoolControl.psm1') -Force

function Write-Step { param([string]$Message) Write-Host ">>> $Message" -ForegroundColor Cyan }
function Write-Ok { param([string]$Message) Write-Host " OK  $Message" -ForegroundColor Green }
function Write-Warn { param([string]$Message) Write-Host "  !  $Message" -ForegroundColor Yellow }
function Write-Plan { param([string]$Message) Write-Host "DRY  $Message" -ForegroundColor DarkGray }
function Write-Fail { param([string]$Message) Write-Host "  X  $Message" -ForegroundColor Red; throw $Message }

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Resolve-ExistingDirectory {
    param([string]$Path, [string]$Name)

    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        throw "$Name does not exist or is not a directory: $Path"
    }

    return (Resolve-Path -LiteralPath $Path).Path.TrimEnd('\', '/')
}

function Assert-SafeDeploymentPath {
    param([string]$Path, [string]$Name)

    $root = [System.IO.Path]::GetPathRoot($Path).TrimEnd('\', '/')
    if ($Path.TrimEnd('\', '/') -eq $root) {
        throw "$Name resolves to a drive root, refusing to continue: $Path"
    }

    if ([string]::IsNullOrWhiteSpace((Split-Path -Leaf $Path))) {
        throw "$Name is not a safe application directory: $Path"
    }
}

function Assert-DevProdPaths {
    param([string]$Dev, [string]$Prod)

    if ($Dev -notmatch '(?i)dev') {
        throw "DevPath must clearly identify a dev deployment path. Refusing path without 'Dev': $Dev"
    }

    if ($Prod -match '(?i)dev') {
        throw "ProdPath appears to be a dev path. Refusing to promote into: $Prod"
    }
}

function Get-DirectorySizeBytes {
    param([string]$Path)

    $total = 0L
    Get-ChildItem -LiteralPath $Path -Recurse -Force -File -ErrorAction SilentlyContinue |
        ForEach-Object { $total += $_.Length }
    return $total
}

function Assert-BackupFreeSpace {
    param([string]$SourcePath, [string]$BackupRootPath)

    $required = Get-DirectorySizeBytes -Path $SourcePath
    $driveRoot = [System.IO.Path]::GetPathRoot((Resolve-Path -LiteralPath $BackupRootPath).Path)
    $drive = Get-PSDrive -Name $driveRoot.TrimEnd('\').TrimEnd(':') -ErrorAction Stop
    $cushion = 500MB
    if ($drive.Free -lt ($required + $cushion)) {
        throw "Insufficient free space for backup. Required about $([math]::Round(($required + $cushion) / 1GB, 2)) GB, available $([math]::Round($drive.Free / 1GB, 2)) GB on $driveRoot"
    }
}

function Remove-OldBackups {
    param([string]$BackupRootPath, [int]$Retention)

    if ($Retention -lt 1) { return }
    if (-not (Test-Path -LiteralPath $BackupRootPath -PathType Container)) {
        if (-not $Apply) { Write-Plan "Skip backup retention cleanup because backup root does not exist yet: $BackupRootPath" }
        return
    }

    $resolvedRoot = (Resolve-Path -LiteralPath $BackupRootPath).Path.TrimEnd('\', '/')
    $driveRoot = [System.IO.Path]::GetPathRoot($resolvedRoot).TrimEnd('\', '/')
    if ($resolvedRoot -eq $driveRoot) {
        throw "BackupRoot resolves to a drive root; refusing retention cleanup: $resolvedRoot"
    }

    $oldBackups = Get-ChildItem -LiteralPath $resolvedRoot -Directory -Filter "ExchangeAdminWeb.backup.*" |
        Sort-Object LastWriteTime -Descending |
        Select-Object -Skip $Retention

    foreach ($old in $oldBackups) {
        if (-not $Apply) {
            Write-Plan "Remove-Item '$($old.FullName)' -Recurse -Force"
        } else {
            Remove-Item -LiteralPath $old.FullName -Recurse -Force
            Write-Ok "Removed old backup $($old.Name)"
        }
    }
}

function Invoke-RobocopyChecked {
    param([string[]]$RobocopyArgs, [string]$Description)

    if (-not $Apply) {
        Write-Plan "robocopy $($RobocopyArgs -join ' ')"
        return
    }

    Write-Step $Description
    & robocopy @RobocopyArgs
    $exit = $LASTEXITCODE
    # Only 0 to 7 are robocopy's success codes. A robocopy that crashed can come back with a
    # negative code, which is a failure too.
    if ($exit -lt 0 -or $exit -ge 8) {
        throw "robocopy failed with exit code $exit during: $Description"
    }

    Write-Ok "$Description completed (robocopy exit $exit)"
}

function Copy-FileChecked {
    param([string]$Source, [string]$Destination)

    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) {
        Write-Warn "Source file not found, skipping: $Source"
        return
    }

    if (-not $Apply) {
        Write-Plan "Copy-Item '$Source' '$Destination' -Force"
        return
    }

    $destinationDir = Split-Path -Parent $Destination
    if (-not (Test-Path -LiteralPath $destinationDir -PathType Container)) {
        New-Item -ItemType Directory -Path $destinationDir -Force | Out-Null
    }

    Copy-Item -LiteralPath $Source -Destination $Destination -Force
    Write-Ok "Copied $(Split-Path -Leaf $Source)"
}

function Set-AppsettingsPathBase {
    # Patches the per-environment identity keys under Application. PublicBaseUrl belongs here for
    # the same reason PathBase does: promotion copies dev's appsettings.json, so without an explicit
    # patch prod would inherit dev's URL and email links would send operators to the dev instance.
    # An empty $PublicBaseUrl leaves any existing prod value untouched rather than blanking it.
    param([string]$AppSettingsPath, [string]$PathBase, [string]$PublicBaseUrl)

    # A dry run plans without the file: with -CopyAppSettings and no prod file, a real run copies it
    # first, and the dry run's copy only printed its plan.
    if (-not $Apply) {
        Write-Plan "Set Application:PathBase in $AppSettingsPath to $PathBase"
        if ($PublicBaseUrl) {
            Write-Plan "Set Application:PublicBaseUrl in $AppSettingsPath to $PublicBaseUrl"
        }
        return
    }

    if (-not (Test-Path -LiteralPath $AppSettingsPath -PathType Leaf)) {
        throw "appsettings.json was not found: $AppSettingsPath"
    }

    $json = Get-Content -LiteralPath $AppSettingsPath -Raw | ConvertFrom-Json
    if (-not (Get-Member -InputObject $json -Name Application -MemberType NoteProperty -ErrorAction SilentlyContinue)) {
        $json | Add-Member -NotePropertyName Application -NotePropertyValue ([pscustomobject]@{})
    }
    if (Get-Member -InputObject $json.Application -Name PathBase -MemberType NoteProperty -ErrorAction SilentlyContinue) {
        $json.Application.PathBase = $PathBase
    } else {
        $json.Application | Add-Member -NotePropertyName PathBase -NotePropertyValue $PathBase
    }
    if ($PublicBaseUrl) {
        if (Get-Member -InputObject $json.Application -Name PublicBaseUrl -MemberType NoteProperty -ErrorAction SilentlyContinue) {
            $json.Application.PublicBaseUrl = $PublicBaseUrl
        } else {
            $json.Application | Add-Member -NotePropertyName PublicBaseUrl -NotePropertyValue $PublicBaseUrl
        }
    }

    $tmp = Join-Path (Split-Path -Parent $AppSettingsPath) ("appsettings.promote.{0}.tmp" -f [guid]::NewGuid().ToString("N"))
    try {
        $json | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $tmp -Encoding UTF8
        Get-Content -LiteralPath $tmp -Raw | ConvertFrom-Json | Out-Null
        # The promotion's rollback undoes prod's appsettings.json only after a write was attempted.
        $script:settingsWriteAttempted = $true
        Move-Item -LiteralPath $tmp -Destination $AppSettingsPath -Force
        Write-Ok "Set Application:PathBase to $PathBase"
        if ($PublicBaseUrl) {
            Write-Ok "Set Application:PublicBaseUrl to $PublicBaseUrl"
        }
    } finally {
        Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    }
}

function Write-AppPoolSharingReport {
    # cdt-58, the cdt-54 report for the promotion. Stopping a pool stops every application it serves,
    # and the checks before the stop below look only at prod: its jobs, and the IIS nodes at or inside
    # the prod folder. Another application under the same pool went down with it unannounced, and its
    # bulk jobs were never read. So name every other application the pool serves, and read the bulk
    # jobs of each. A warning, never a refusal: tools\JobStateWarning.psm1 records the owner's policy
    # for what a recycle interrupts - warn, do not hard-block - and nothing of theirs is replaced, since
    # a node inside the prod folder is refused before the stop whatever its pool (aud-a38i). An
    # unreadable IIS listing is a warning here: the folder check after this reads the same listing,
    # and refuses it, before the stop.
    # A folder that is not on disk is not read: it holds no jobs database, and Join-Path throws on a
    # drive that does not exist, which would turn this warning into a refusal.
    # Sweep item 36: -PlanOnly, from the dry run, reads IIS the same way but reads no bulk jobs with
    # the db tool - the job check prints its plan line instead.
    param(
        [string]$Name,
        [string]$PublishPath,
        [string]$AppPath,
        [switch]$PlanOnly
    )

    try {
        $others = @(Get-AppPoolOtherApplication -Name $Name -PhysicalPath $PublishPath)
    } catch {
        Write-Warn "Stopping app pool '$Name' may stop other IIS applications too, and their active bulk jobs are not read: $($_.Exception.Message)"
        return
    }
    if ($others.Count -eq 0) {
        Write-Host "       App pool '$Name' serves no IIS application other than prod at '$PublishPath': stopping it stops nothing else." -ForegroundColor DarkGray
        return
    }
    $named = @($others | ForEach-Object { "$($_.Location) with its files at '$($_.PhysicalPath)'" }) -join '; '
    Write-Warn "App pool '$Name' also serves $($others.Count) other IIS application(s), which stop with it: $named."
    foreach ($other in $others) {
        $otherFolder = ConvertTo-ComparablePhysicalPath $other.PhysicalPath
        if (-not $otherFolder -or -not [System.IO.Directory]::Exists($otherFolder)) { continue }
        $otherConfigDir = Join-Path $otherFolder 'config'
        Write-Host "       Active bulk jobs of IIS application $($other.Location), with its files at '$($other.PhysicalPath)', which stops with the pool:" -ForegroundColor DarkGray
        Assert-NoActiveBulkJobsBeforeRecycle -ConfigDir $otherConfigDir -AppPath $AppPath -PlanOnly:$PlanOnly | Out-Null
    }
}

function Stop-AppPoolChecked {
    param(
        [string]$Name,
        [string]$ConfigDir,
        [string]$AppPath,
        [string]$PublishPath,
        # Sweep item 36. Why the dry run cannot read IIS (not elevated, no IIS: drive), or empty
        # when it can. Only the dry run reads it.
        [string]$PlanIisUnavailable
    )

    if (-not $Apply) {
        Write-Plan "Get-AppPoolOtherApplication -Name $Name -PhysicalPath $PublishPath (name the IIS applications this pool serves besides prod, which stop with it, and read their active bulk jobs)"
        Write-Plan "Assert-AppPoolServesPath -Name $Name -PhysicalPath $PublishPath -NestedNodes Refuse (refuse unless IIS serves that folder from this pool and no other, and nothing else is rooted inside it: the mirror replaces the whole folder)"
        Write-Plan "Stop-AppPoolVerified -Name $Name (refuse to promote unless IIS confirms it Stopped)"
        if ($ConfigDir) { Assert-NoActiveBulkJobsBeforeRecycle -ConfigDir $ConfigDir -AppPath $AppPath -PlanOnly | Out-Null }
        # Sweep item 36. The dry run used to print these as plan lines and read nothing from IIS, so
        # it could not catch what the real run's IIS checks refuse (cdt-61). It now makes the same two
        # reads - both read-only - and prints their answers; a refusal is printed, not thrown, and
        # nothing is stopped. Without IIS (not elevated, no IIS: drive) it says they were not run.
        if ($PlanIisUnavailable) {
            Write-Warn "The IIS checks before the stop were NOT run in this dry run: $PlanIisUnavailable. Run the dry run elevated, in Windows PowerShell 5.1 on the IIS server, to have them run."
            return
        }
        Write-AppPoolSharingReport -Name $Name -PublishPath $PublishPath -AppPath $AppPath -PlanOnly
        try {
            $served = @(Assert-AppPoolServesPath -Name $Name -PhysicalPath $PublishPath -NestedNodes Refuse)
            $named = @($served | ForEach-Object { "$($_.Location) under '$($_.ApplicationPool)'" }) -join '; '
            Write-Ok "Dry run: IIS serves $PublishPath from app pool $Name alone ($named), with nothing rooted inside it"
        } catch {
            Write-Warn "Dry run: a real promotion REFUSES here, before stopping anything: $($_.Exception.Message)"
        }
        return
    }

    Write-Step "Stopping prod app pool: $Name"
    # cdt-58: the stop takes down every application the pool serves, not only prod. Name the others
    # and read their active bulk jobs first - a warning, as for prod's own next.
    Write-AppPoolSharingReport -Name $Name -PublishPath $PublishPath -AppPath $AppPath
    # Warn (do not block) if a durable bulk job is active - recycling interrupts it.
    if ($ConfigDir) { Assert-NoActiveBulkJobsBeforeRecycle -ConfigDir $ConfigDir -AppPath $AppPath | Out-Null }
    # aud-a38c: before stopping anything, ask IIS which pools serve the folder about to be
    # replaced. Confirming that the NAMED pool stopped proves nothing when prod runs under a
    # different one - a wrong but existing -ProdAppPoolName would be stopped, confirmed and
    # mirrored past. deploy.ps1 makes the same check, keyed on its site and alias.
    # aud-a38j: -NestedNodes Refuse, because the mirror below replaces the whole prod folder and
    # purges what dev's output lacks - a node rooted inside it would lose its files whatever pool
    # serves it (aud-a38i).
    $null = Assert-AppPoolServesPath -Name $Name -PhysicalPath $PublishPath -NestedNodes Refuse
    # aud-a38b: this was a bare Stop-WebAppPool and a three-second sleep - a guess about how
    # long a worker takes to exit - and then robocopy /MIR replaced the files of the live prod
    # application whether or not it had. Stop, then CONFIRM: Stop-AppPoolVerified polls IIS
    # until the pool reports Stopped, and throws if it never does or its state cannot be read.
    #
    # The one result that neither throws nor means Stopped is 'Absent'. That is right for a
    # first install, where nothing is serving yet; it is wrong here, where the prod application
    # about to be replaced must exist. So nothing but 'Stopped' gets past this point.
    #
    # Sweep item 38: from here on prod may be stopped, so the finally around the promotion restarts
    # it whatever happens next - a stop that times out included. 'Absent' asked nothing to stop.
    $script:prodStopRequested = $true
    $poolState = Stop-AppPoolVerified -Name $Name
    if ($poolState -eq 'Absent') { $script:prodStopRequested = $false }
    if ($poolState -ne 'Stopped') {
        if ($poolState -eq 'Absent') {
            Write-Fail "Prod app pool '$Name' does not exist. Prod must exist to be promoted to: a promotion replaces the files of the running prod application, so check -ProdAppPoolName. Nothing was promoted; prod is unchanged."
        }
        Write-Fail "Prod app pool '$Name' was not confirmed stopped (IIS reported '$poolState'). Refusing to mirror over it. Nothing was promoted; prod is unchanged."
    }
    Write-Ok "Prod app pool $Name confirmed stopped"
}

function Start-AppPoolChecked {
    param([string]$Name)

    if (-not $Apply) {
        Write-Plan "Start-WebAppPool -Name $Name"
        return
    }

    Write-Step "Starting prod app pool: $Name"
    # A38: confirm it, do not announce it. IIS accepts the request and can still leave the
    # pool stopped - a bad identity password, a missing runtime, rapid-fail protection.
    $null = Start-AppPoolVerified -Name $Name
    Write-Ok "Prod app pool confirmed running"
}

$dev = Resolve-ExistingDirectory $DevPath "DevPath"
$prod = Resolve-ExistingDirectory $ProdPath "ProdPath"
Assert-SafeDeploymentPath $dev "DevPath"
Assert-SafeDeploymentPath $prod "ProdPath"
Assert-DevProdPaths -Dev $dev -Prod $prod

if ($dev.Equals($prod, [StringComparison]::OrdinalIgnoreCase)) {
    throw "DevPath and ProdPath resolve to the same directory. Refusing to continue."
}

if ($Apply -and -not $IUnderstandThisOverwritesProd) {
    throw "Apply mode requires -IUnderstandThisOverwritesProd to confirm this promotion overwrites the prod publish folder."
}

if (-not $BackupRoot) { $BackupRoot = "D:\backups\ExchangeAdminWeb" }
if (-not (Test-Path -LiteralPath $BackupRoot -PathType Container)) {
    if ($Apply) { New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null }
    else { Write-Plan "New-Item -ItemType Directory '$BackupRoot'" }
}
$backupRootResolved = if (Test-Path -LiteralPath $BackupRoot) { (Resolve-Path -LiteralPath $BackupRoot).Path } else { $BackupRoot }
$timestamp = Get-Date -Format "yyyyMMddHHmmss"
$backup = Join-Path $backupRootResolved ("ExchangeAdminWeb.backup.$timestamp")

Write-Host ""
Write-Host "ExchangeAdminWeb dev-to-prod promotion" -ForegroundColor Magenta
Write-Host "  Dev        : $dev" -ForegroundColor DarkGray
Write-Host "  Prod       : $prod" -ForegroundColor DarkGray
Write-Host "  Backup     : $backup" -ForegroundColor DarkGray
Write-Host "  App pool   : $ProdAppPoolName" -ForegroundColor DarkGray
Write-Host "  PathBase   : $ProdPathBase" -ForegroundColor DarkGray
Write-Host "  PublicUrl  : $(if ($ProdPublicBaseUrl) { $ProdPublicBaseUrl } else { '(unchanged)' })" -ForegroundColor DarkGray
Write-Host "  Mode       : $(if ($Apply) { 'APPLY' } else { 'DRY RUN' })" -ForegroundColor DarkGray
Write-Host ""

if (-not $Apply) {
    Write-Warn "Dry run only. Re-run with -Apply to make changes."
}

if ($Apply) {
    if (-not (Test-IsAdministrator)) { throw "Run this script from an elevated PowerShell session when using -Apply." }
    Import-Module WebAdministration -ErrorAction Stop
    # aud-a38d: under PowerShell 7 WebAdministration loads through the compatibility session
    # WITHOUT its IIS: drive, and the pool helpers' Test-Path IIS:\AppPools\... then reads every
    # pool as absent - the verified stop refuses a pool that exists, the verified start reports
    # prod down. Checking that the module loaded would not catch it: it does load. deploy.ps1
    # refuses here for the same reason, and so does this, before any work is done.
    if (-not (Get-PSDrive -Name IIS -ErrorAction SilentlyContinue)) {
        Write-Fail "The IIS: drive is unavailable after importing WebAdministration, so no app pool can be seen - every one would read as absent. Run this script in Windows PowerShell 5.1 on the IIS server; the WebAdministration provider does not load under PowerShell 7. Prod was not touched."
    }
    Assert-BackupFreeSpace -SourcePath $prod -BackupRootPath $backupRootResolved
} else {
    Write-Plan "Import-Module WebAdministration, and refuse unless its IIS: drive is available (Windows PowerShell 5.1)"
    # Sweep item 36: the dry run loads IIS too, when it can, so it can make the real run's read-only
    # IIS checks before the stop (Stop-AppPoolChecked). Loading a module writes nothing. When it
    # cannot, the checks say so where they would run.
    $planIisUnavailable = $null
    if (-not (Test-IsAdministrator)) {
        $planIisUnavailable = 'this session is not elevated'
    } else {
        try {
            Import-Module WebAdministration -ErrorAction Stop
            if (-not (Get-PSDrive -Name IIS -ErrorAction SilentlyContinue)) {
                $planIisUnavailable = 'the IIS: drive is unavailable after importing WebAdministration (it does not load under PowerShell 7)'
            }
        } catch {
            $planIisUnavailable = "WebAdministration did not load: $($_.Exception.Message)"
        }
    }
    Write-Plan "Check free space in $backupRootResolved for prod backup"
}

$devAppSettings = Join-Path $dev "appsettings.json"
$prodAppSettings = Join-Path $prod "appsettings.json"
# A rollback is not complete if this file was here at the start and is not a file at its end.
$settingsFileAtStart = Test-Path -LiteralPath $prodAppSettings -PathType Leaf
if (-not (Test-Path -LiteralPath $devAppSettings -PathType Leaf)) { throw "Dev appsettings.json not found: $devAppSettings" }
if (-not (Test-Path -LiteralPath $prodAppSettings -PathType Leaf) -and -not $CopyAppSettings) {
    throw "Prod appsettings.json not found. Use -CopyAppSettings only if dev appsettings is intended for prod after PathBase patching."
}

$devConfig = Get-Content -LiteralPath $devAppSettings -Raw | ConvertFrom-Json
if (($devConfig.Application.PathBase -as [string]) -ne "/ExchangeAdminWebDev") {
    Write-Warn "Dev Application:PathBase is '$($devConfig.Application.PathBase)', expected /ExchangeAdminWebDev. Continuing because prod will be patched to $ProdPathBase."
}

Invoke-RobocopyChecked -Description "Backing up prod publish folder" -RobocopyArgs @(
    $prod, $backup,
    '/MIR',
    '/XD', 'logs',
    '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:1'
)

# The publish-folder backup above includes config/ via robocopy, but a robocopy of a LIVE WAL
# database can be torn/inconsistent - so additionally capture a verified online backup of the
# config DB prod opens into the same backup folder. That DB is the file named by prod's
# ConfigStore:Path when set (the database SHARED with dev - promotion never copies or replaces
# it, decision 2026-09-04), else prod's own config\exchangeadmin.db. With the key set the file
# MUST exist - a missing shared database stops the promotion here, before anything changes,
# because prod would not start against it (the app never creates a configured database). No-op
# on a pre-SQLite prod without the key (returns null). Throws/aborts if the live DB fails its
# integrity check (owner decision 2026-06-18).
$prodConfigStorePathSetting = Get-ConfigStorePathSetting -PublishPath $prod
$prodConfigDbPath = Resolve-ConfigDbPath -PublishPath $prod
if ($prodConfigStorePathSetting -and -not (Test-IsSqliteConfigDbPresent -DbPath $prodConfigDbPath)) {
    Write-Fail "Prod's ConfigStore:Path names '$prodConfigDbPath' but no database exists there. Prod will not start against a missing shared database (the app never creates one). Fix the key or restore the file before promoting. Nothing was changed."
}
# The rollback mirrors this folder into prod's, and excludes the database backup by its file name,
# so no copy of the production configuration lands in the site folder.
$prodDbBackup = $null
$rollbackDbExclude = @()
if ($Apply) {
    $prodDbBackup = Backup-SqliteConfigDb -DbPath $prodConfigDbPath -DestDir $backup -Timestamp $timestamp -AppPath $dev
    if ($prodDbBackup) {
        Write-Ok "Config DB ($prodConfigDbPath) backed up (verified) to $prodDbBackup"
        $rollbackDbExclude = @(Split-Path -Leaf $prodDbBackup)
    }
} else {
    $configDbToolPlan = Resolve-ConfigDbTool -AppPath $dev -PlanOnly
    Write-Plan "Verified online backup of the config DB at $prodConfigDbPath (if present) into $backup via $($configDbToolPlan.Summary) backup"
    # Sweep item 12: whether the real run would refuse to run the tool from the dev folder.
    Write-Plan $configDbToolPlan.AclSummary
}

$promotionFailed = $false
$rolledBack = $false
# A38: a restart failure is its own outcome, reported alongside the promotion verdict rather
# than replacing it.
$poolStartError = $null
# Sweep item 38. The stop used to sit outside this try, so that a pool which would not confirm
# stopped was never answered with a rollback (aud-a38b). But it also left nothing to restart prod:
# a stop that took longer than the wait ended the run with prod stopping and down. It is inside
# now, and two flags keep aud-a38b's rule: the catch rolls back only once the mirror has started
# ($mirrorStarted), and the finally restarts prod only once a stop was asked for
# ($prodStopRequested) - a refusal before the stop changes nothing and starts nothing.
$script:prodStopRequested = $false
$mirrorStarted = $false
# The settings step makes this run's only writes to prod's appsettings.json: the -CopyAppSettings
# copy, and the replace at the end of Set-AppsettingsPathBase. Each sets the flag below just before
# it writes. Just before the step, the file's state is held in memory - whether it exists, and its
# exact bytes. A rollback after a write was attempted puts that state back if the file differs from
# it now; when no write was attempted the rollback does not read, compare or write the file.
$script:settingsWriteAttempted = $false
$settingsExistedBeforeStep = $false
$settingsBytesBeforeStep = $null
# Set when putting the file back failed, or when it is missing at the end of a rollback, for the verdict.
$settingsRestoreError = $null
$settingsMissingError = $null
$noBackupForRollback = $false
$promotionError = $null
try {
    Stop-AppPoolChecked -Name $ProdAppPoolName -ConfigDir (Join-Path $prod "config") -AppPath $dev -PublishPath $prod -PlanIisUnavailable $planIisUnavailable

    $mirrorStarted = $true
    Invoke-RobocopyChecked -Description "Promoting dev binaries to prod" -RobocopyArgs @(
        $dev, $prod,
        '/MIR',
        '/XF', 'appsettings*.json',
        '/XD', 'logs', 'config',
        '/NFL', '/NDL', '/NJH', '/NJS', '/R:2', '/W:1'
    )

    # A failed read throws here, before any write, so the rollback leaves the file alone.
    if ($Apply -and (Test-Path -LiteralPath $prodAppSettings -PathType Leaf)) {
        $settingsBytesBeforeStep = [System.IO.File]::ReadAllBytes($prodAppSettings)
        $settingsExistedBeforeStep = $true
    }
    if ($CopyAppSettings) {
        if ($Apply) { $script:settingsWriteAttempted = $true }
        Copy-FileChecked -Source $devAppSettings -Destination $prodAppSettings
    }

    Set-AppsettingsPathBase -AppSettingsPath $prodAppSettings -PathBase $ProdPathBase -PublicBaseUrl $ProdPublicBaseUrl

    # No config step: the config database is shared by both instances and already holds
    # whatever dev saved (SharedConfigDb-Plan AC7). New tables reach prod through the shared
    # file - whichever build starts first migrates it and the other accepts it.
    if (-not $Apply) {
        Write-Plan "Config database at $prodConfigDbPath is shared with dev and is NOT copied or replaced by promotion"
        Write-Plan "If the mirror or the settings step fails: robocopy $backup $prod /MIR /XF appsettings*.json exchangeadmin.$timestamp.db /XD logs config (the binaries are rolled back; prod's settings files, and the database backup when one was taken, are not copied into prod), and, whether or not that restore succeeds, if this run attempted a write to $prodAppSettings and it now differs from its state just before the settings step (held in memory), put that state back in place and read it back (or remove the file if there was none); if either does not complete does not complete, app pool $ProdAppPoolName is LEFT STOPPED for a manual restore from $backup"
    }
} catch {
    $promotionFailed = $true
    $promotionError = $_.Exception.Message
    Write-Host ""
    Write-Host "  X  Promotion FAILED: $_" -ForegroundColor Red
    Write-Host ""

    if (-not $mirrorStarted) {
        # aud-a38b: refused at the stop or before it. Nothing was mirrored, so there is nothing to roll
        # back - a rollback here would mirror the backup over an application that may not have stopped.
        Write-Warn "Nothing was mirrored over prod, so there is nothing to roll back."
    } elseif ($Apply -and (Test-Path -LiteralPath $backup -PathType Container)) {
        Write-Step "Rolling back prod binaries from backup: $backup"
        $binariesRestored = $false
        try {
            # Binaries only: config\ is excluded so the rollback never touches the per-instance
            # jobs database or a per-instance config DB, and the shared config database (outside
            # the publish folder) was never changed by this promotion. Restoring the verified DB
            # backup would roll back dev's live data too, so it is a deliberate manual act.
            # appsettings*.json is excluded exactly as the forward mirror excludes it: the mirror
            # never changed those files, and the backup's copies may be older than prod's. The
            # verified database backup in the backup folder is excluded by its file name.
            & robocopy $backup $prod '/MIR' '/XF' 'appsettings*.json' @rollbackDbExclude '/XD' 'logs' 'config' '/NFL' '/NDL' '/NJH' '/NJS' '/R:2' '/W:1'
            # As in Invoke-RobocopyChecked: only 0 to 7 are success; a negative code is a crash.
            if ($LASTEXITCODE -lt 0 -or $LASTEXITCODE -ge 8) {
                Write-Host "  X  Rollback robocopy failed with exit code $LASTEXITCODE - prod's binaries may be part old, part new" -ForegroundColor Red
            } else {
                $binariesRestored = $true
                Write-Ok "Prod's binaries restored from the backup (robocopy exit $LASTEXITCODE)"
            }
        } catch {
            Write-Host "  X  Rollback robocopy failed: $_ - prod's binaries may be part old, part new" -ForegroundColor Red
        }

        # Undo this run's writes to appsettings.json, whatever became of the binary restore: the
        # file is compared with its state just before the settings step and, if it differs,
        # written back in place (it keeps its own permissions) and read back.
        $settingsRestored = $true
        if ($script:settingsWriteAttempted) {
            $settingsRestored = $false
            try {
                $isFile = Test-Path -LiteralPath $prodAppSettings -PathType Leaf
                $isPresent = Test-Path -LiteralPath $prodAppSettings
                if ($settingsExistedBeforeStep) {
                    if (-not $isFile) { throw "there is no file at $prodAppSettings (a directory, or nothing)" }
                    if ([Convert]::ToBase64String([System.IO.File]::ReadAllBytes($prodAppSettings)) -ceq [Convert]::ToBase64String($settingsBytesBeforeStep)) {
                        Write-Ok "Prod's appsettings.json is as it was before this promotion's settings step; left as it is"
                    } else {
                        [System.IO.File]::WriteAllBytes($prodAppSettings, $settingsBytesBeforeStep)
                        if ([Convert]::ToBase64String([System.IO.File]::ReadAllBytes($prodAppSettings)) -cne [Convert]::ToBase64String($settingsBytesBeforeStep)) {
                            throw "what was read back from $prodAppSettings is not what was written"
                        }
                        Write-Ok "Put prod's appsettings.json back as it was before this promotion's settings step (read back and matched)"
                    }
                } elseif ($isPresent) {
                    if (-not $isFile) { throw "something other than a file is at $prodAppSettings" }
                    Remove-Item -LiteralPath $prodAppSettings -Force -ErrorAction Stop
                    if (Test-Path -LiteralPath $prodAppSettings) { throw "$prodAppSettings is still there after it was removed" }
                    Write-Ok "Removed the appsettings.json this promotion's settings step wrote: there was none before that step"
                } else {
                    Write-Ok "There was no appsettings.json before this promotion's settings step and there is none now"
                }
                $settingsRestored = $true
            } catch {
                $settingsRestoreError = "Prod's appsettings.json may be incomplete or not as it was before this promotion's settings step ($($_.Exception.Message))."
                $backupSettings = Join-Path $backup 'appsettings.json'
                if (-not $settingsExistedBeforeStep) {
                    $settingsRestoreError += " There was no appsettings.json before the settings step: remove $prodAppSettings by hand once nothing holds it."
                } elseif (Test-Path -LiteralPath $backupSettings -PathType Leaf) {
                    $settingsRestoreError += " The backup's copy, $backupSettings, is from before the promotion and may be older than the last edit to it."
                }
                Write-Host "  X  $settingsRestoreError" -ForegroundColor Red
            }
        }

        if ($settingsFileAtStart -and -not (Test-Path -LiteralPath $prodAppSettings -PathType Leaf)) {
            $backupSettings = Join-Path $backup 'appsettings.json'
            $settingsMissingError = "Prod's appsettings.json, $prodAppSettings, was a file when this promotion started and is not one now."
            if (Test-Path -LiteralPath $backupSettings -PathType Leaf) {
                $settingsMissingError += " The backup's copy, $backupSettings, is from before the promotion and may be older than the last edit to it."
            }
            Write-Host "  X  $settingsMissingError" -ForegroundColor Red
        }

        if ($binariesRestored -and $settingsRestored -and -not $settingsMissingError) {
            # The path the backup helper returned, or nothing when there was no database to back up.
            if ($prodDbBackup) {
                Write-Warn "The config database ($prodConfigDbPath) was not changed by this promotion and is NOT restored by the rollback (it is shared with dev). A verified pre-promotion backup is at $prodDbBackup should you decide to restore it by hand - stop BOTH app pools first."
            } else {
                Write-Warn "There was no config database at $prodConfigDbPath when this promotion started, so none was backed up; the rollback does not touch the config database."
            }
            $rolledBack = $true
            Write-Ok "Rolled back prod binaries to pre-promotion state"
        }
    } else {
        Write-Warn "No backup available for automatic rollback. Restore manually."
        if ($Apply) { $noBackupForRollback = $true }
    }
} finally {
    # A38. This must always run - but it must never be the thing that throws. An exception
    # raised in a finally block REPLACES whatever was propagating, so a failed restart used
    # to erase the promotion and rollback verdict below and surface only the pool error.
    # The operator then could not tell whether prod held old binaries or new ones.
    # Sweep item 38: a dry run plans the start as before; a real run starts prod only if it asked it
    # to stop. And not when the mirror started and the rollback did not complete: prod's folder is
    # then part old, part new, part restored, and the pool is deliberately LEFT STOPPED rather than
    # serve it.
    $rollbackIncomplete = $promotionFailed -and $mirrorStarted -and -not $rolledBack
    try {
        if (-not $Apply -or ($script:prodStopRequested -and -not $rollbackIncomplete)) { Start-AppPoolChecked -Name $ProdAppPoolName }
    } catch {
        $poolStartError = $_.Exception.Message
        Write-Host "  X  Prod app pool did not start: $poolStartError" -ForegroundColor Red
    }
}

if ($promotionFailed) {
    $verdict = if (-not $mirrorStarted) {
        "Promotion refused before anything was mirrored: $promotionError Prod's files are unchanged.$(if ($script:prodStopRequested -and -not $poolStartError) { ' Prod''s app pool was started again.' })"
    } elseif ($rolledBack) {
        "Promotion failed and was rolled back. Prod has been restored from backup."
    } else {
        # A manual restore uses the rollback's own exclusions, so it neither puts older settings
        # files back nor copies the database backup into the site folder.
        $manualRestore = 'robocopy "{0}" "{1}" /MIR /XF appsettings*.json{2} /XD logs config' -f $backup, $prod, $(if (@($rollbackDbExclude).Count -gt 0) { ' ' + @($rollbackDbExclude)[0] } else { '' })
        $howToRestore = if ($noBackupForRollback) {
            "There is no backup folder at $backup to restore prod's files from."
        } else {
            "Restore prod's files by hand with: $manualRestore"
        }
        $leftStopped = if ($Apply -and $script:prodStopRequested) { " Prod's app pool '$ProdAppPoolName' was deliberately LEFT STOPPED so it does not serve a part-restored folder; start it by hand once prod's files are right." } else { '' }
        $settingsNote = ''
        if ($settingsRestoreError) { $settingsNote += " $settingsRestoreError" }
        if ($settingsMissingError) { $settingsNote += " $settingsMissingError" }
        "Promotion failed and automatic rollback did not complete. Prod may be in an inconsistent state. $howToRestore$leftStopped$settingsNote"
    }

    # Both facts, not whichever threw last.
    if ($poolStartError) {
        $verdict += " The prod app pool is also NOT running ($poolStartError) - prod is DOWN until it is started by hand."
    }

    throw $verdict
}

# A38: the case the old shape could not report at all - the promotion worked, the files are
# in place, and the application is down.
if ($poolStartError) {
    throw "Promotion completed and prod now holds the new binaries, but the app pool did not start ($poolStartError). Prod is DOWN until it is started by hand. Backup: $backup"
}

Remove-OldBackups -BackupRootPath $backupRootResolved -Retention $BackupRetention

Write-Host ""
if ($Apply) {
    Write-Ok "Promotion complete. Backup: $backup"
    Write-Host "Validate: https://<server>$ProdPathBase" -ForegroundColor Cyan
    Write-Host "The config database ($prodConfigDbPath) is shared with dev and was not changed." -ForegroundColor DarkGray
} else {
    Write-Warn "No changes were made. Re-run with -Apply after reviewing the dry-run output."
}

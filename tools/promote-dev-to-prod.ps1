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

# Console output is best-effort: a host that cannot be written to must not skip the step after a
# message (the start of prod's pool among them) or replace the error a run ends with.
function Write-Step { param([string]$Message) try { Write-Host ">>> $Message" -ForegroundColor Cyan } catch { $null = $_ } }
function Write-Ok { param([string]$Message) try { Write-Host " OK  $Message" -ForegroundColor Green } catch { $null = $_ } }
function Write-Warn { param([string]$Message) try { Write-Host "  !  $Message" -ForegroundColor Yellow } catch { $null = $_ } }
function Write-Plan { param([string]$Message) try { Write-Host "DRY  $Message" -ForegroundColor DarkGray } catch { $null = $_ } }
function Write-Fail { param([string]$Message) try { Write-Host "  X  $Message" -ForegroundColor Red } catch { $null = $_ }; throw $Message }

function Test-IsLaunchFailure {
    # Whether an error is a program that could not be launched at all, as opposed to one that ran
    # and answered with an exit code.
    param([System.Exception]$Exception)
    ($Exception -is [System.Management.Automation.CommandNotFoundException]) -or ($Exception -is [System.Management.Automation.ApplicationFailedException])
}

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

    # A dry run with -CopyAppSettings plans without the file: a real run copies it first, and the dry
    # run's copy only printed its plan. Every other run refuses a missing file.
    if (($Apply -or -not $CopyAppSettings) -and -not (Test-Path -LiteralPath $AppSettingsPath -PathType Leaf)) {
        throw "appsettings.json was not found: $AppSettingsPath"
    }

    if (-not $Apply) {
        Write-Plan "Set Application:PathBase in $AppSettingsPath to $PathBase"
        if ($PublicBaseUrl) {
            Write-Plan "Set Application:PublicBaseUrl in $AppSettingsPath to $PublicBaseUrl"
        }
        return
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
        Move-Item -LiteralPath $tmp -Destination $AppSettingsPath -Force
        Write-Ok "Set Application:PathBase to $PathBase"
        if ($PublicBaseUrl) {
            Write-Ok "Set Application:PublicBaseUrl to $PublicBaseUrl"
        }
    } finally {
        Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    }
}

function Get-RecoveryPathState {
    # Whether a file (Leaf) or folder (Container) that a recovery message names is there as that kind,
    # checked as the message is written. It never throws: a check that fails says so, and the message
    # is still printed.
    param([string]$Path, [ValidateSet('Leaf', 'Container')][string]$PathType)

    try {
        if (Test-Path -LiteralPath $Path -PathType $PathType) { 'is there' } else { 'is not there now' }
    } catch {
        'could not be checked'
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

# The forward mirror and the rollback remove every file the build they copy lacks from prod's folder,
# except under folders named config or logs. A config database prod opens elsewhere inside that folder
# would be deleted, so the promotion refuses, in a dry run as in a real one, before its first write (the
# backup root) and before anything is backed up, stopped or mirrored. A prod appsettings.json that
# cannot be read refuses here, as it does below.
$mirrorRefusal = Get-ConfigDbMirrorRefusal -DbPath (Resolve-ConfigDbPath -PublishPath $prod) -SiteFolder $prod -PhysicalPath ${function:Resolve-FinalPhysicalPath}
if ($mirrorRefusal) { Write-Fail "$mirrorRefusal Nothing was promoted; prod is unchanged." }
# With -CopyAppSettings prod then runs on dev's appsettings.json, so the database that file names -
# or, without the key, prod's own config\exchangeadmin.db - must be out of the mirror's reach too.
$incomingMirrorRefusal = $null
if ($CopyAppSettings) {
    $incomingMirrorRefusal = Get-ConfigDbMirrorRefusal -DbPath (Resolve-ConfigDbPath -PublishPath $prod -SettingsFolder $dev) -SiteFolder $prod -PhysicalPath ${function:Resolve-FinalPhysicalPath}
}
if ($incomingMirrorRefusal) { Write-Fail "With -CopyAppSettings prod will run on dev's $(Join-Path $dev 'appsettings.json'), and the database it names is in the mirror's reach. $incomingMirrorRefusal Nothing was promoted; prod is unchanged." }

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
# The settings were read again here, after the folder backup, so the database they name now - and
# with -CopyAppSettings the one dev's file names - is checked again before it is backed up. Prod's
# pool has not been asked to stop yet, so this refusal leaves nothing to start.
$backupMirrorRefusal = Get-ConfigDbMirrorRefusal -DbPath $prodConfigDbPath -SiteFolder $prod -PhysicalPath ${function:Resolve-FinalPhysicalPath}
if (-not $backupMirrorRefusal -and $CopyAppSettings) {
    $backupMirrorRefusal = Get-ConfigDbMirrorRefusal -DbPath (Resolve-ConfigDbPath -PublishPath $prod -SettingsFolder $dev) -SiteFolder $prod -PhysicalPath ${function:Resolve-FinalPhysicalPath}
}
if ($backupMirrorRefusal) { Write-Fail "$backupMirrorRefusal (The settings changed while this run backed up prod's folder.) Nothing was promoted; prod's files are unchanged." }
if ($prodConfigStorePathSetting -and -not (Test-IsSqliteConfigDbPresent -DbPath $prodConfigDbPath)) {
    Write-Fail "Prod's ConfigStore:Path names '$prodConfigDbPath' but no database exists there. Prod will not start against a missing shared database (the app never creates one). Fix the key or restore the file before promoting. Nothing was changed."
}
# The file the backup helper wrote, or nothing when there was no database to back up. The rollback
# mirrors the backup folder into prod's and excludes this file by its full path.
$prodDbBackup = $null
if ($Apply) {
    $prodDbBackup = Backup-SqliteConfigDb -DbPath $prodConfigDbPath -DestDir $backup -Timestamp $timestamp -AppPath $dev
    if ($prodDbBackup) { Write-Ok "Config DB ($prodConfigDbPath) backed up (verified) to $prodDbBackup" }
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
# Set just before the settings step. With -CopyAppSettings that step replaces prod's settings with
# dev's, so a rollback after it restores the settings files from the backup; in every other case the
# rollback leaves them as they are (without -CopyAppSettings the step's only write is its last).
$settingsStepReached = $false
# Why the rollback did not complete; whether its copy succeeded; and what the check of prod's
# appsettings.json found afterwards (missing, or the error of a check that could not be made).
$rollbackError = $null
# What each copy is known to have done to prod's folder: the mirror could not be launched at all;
# the rollback's robocopy ran and answered (any exit code); it answered 0 to 7.
$mirrorNotLaunched = $false
$rollbackCopyAnswered = $false
$rollbackCopySucceeded = $false
# The rollback's mirror itself exited 0 to 7, whatever the copy back of the settings file then did.
$rollbackMirrorSucceeded = $false
$settingsMissingAtEnd = $false
$settingsCheckError = $null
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

    $settingsStepReached = $true
    if ($CopyAppSettings) {
        Copy-FileChecked -Source $devAppSettings -Destination $prodAppSettings
    }

    Set-AppsettingsPathBase -AppSettingsPath $prodAppSettings -PathBase $ProdPathBase -PublicBaseUrl $ProdPublicBaseUrl

    # No config step: the config database is shared by both instances and already holds
    # whatever dev saved (SharedConfigDb-Plan AC7). New tables reach prod through the shared
    # file - whichever build starts first migrates it and the other accepts it.
    if (-not $Apply) {
        Write-Plan "Config database at $prodConfigDbPath is shared with dev and is NOT copied or replaced by promotion"
        $planSettings = if ($CopyAppSettings) {
            "/XF appsettings*.json if the mirror fails (prod's settings files are left as they are), and no settings exclusion if the settings step fails (prod's settings files come back from the backup, and its appsettings.json is then copied back by name, undoing the copy of dev's)"
        } else {
            "/XF appsettings*.json (prod's settings files are left as they are)"
        }
        Write-Plan "If the mirror or the settings step fails: robocopy $backup $prod /MIR $planSettings, plus /XF of the database backup's full path when a database backup is taken, /XD logs config and that same full path, so nothing at it is copied, file or folder. The rollback is complete only if (1) that robocopy runs and exits 0 to 7, (2) $prodAppSettings, if it was a file when the promotion started, is a file afterwards, and (3) that check itself succeeds; otherwise the verdict says what to copy by hand from $backup. Either way app pool $ProdAppPoolName is started again"
    }
} catch {
    $promotionFailed = $true
    $promotionError = $_.Exception.Message
    # The mirror is the only step between $mirrorStarted and $settingsStepReached.
    $mirrorNotLaunched = $mirrorStarted -and -not $settingsStepReached -and (Test-IsLaunchFailure $_.Exception)
    try {
        Write-Host ""
        Write-Host "  X  Promotion FAILED: $_" -ForegroundColor Red
        Write-Host ""
    } catch { $null = $_ }

    if (-not $mirrorStarted) {
        # aud-a38b: refused at the stop or before it. Nothing was mirrored, so there is nothing to roll
        # back - a rollback here would mirror the backup over an application that may not have stopped.
        Write-Warn "Nothing was mirrored over prod, so there is nothing to roll back."
    } elseif ($Apply) {
        # Every check, robocopy and exit-code test of the rollback is inside this try: whatever fails
        # ends in its catch with the reason kept for the verdict, and the rollback not complete.
        try {
            if (-not (Test-Path -LiteralPath $backup -PathType Container)) {
                Write-Warn "No backup available for automatic rollback. Restore manually."
            } else {
                Write-Step "Rolling back prod binaries from backup: $backup"
                # Binaries only: config\ is excluded so the rollback never touches the per-instance
                # jobs database or a per-instance config DB, and the shared config database (outside
                # the publish folder) was never changed by this promotion. Restoring the verified DB
                # backup would roll back dev's live data too, so it is a deliberate manual act; the
                # backup of it in the backup folder is excluded by its full path under /XF and /XD
                # both, since /XF matches only files, so nothing at that path is copied into the site
                # folder, file or folder. The settings files are excluded as the forward mirror
                # excludes them, unless this run was told to replace them with dev's and got as far
                # as doing so: then they come back from the backup, and one the copy created where
                # prod had none is purged.
                $rollbackExcludes = @()
                if (-not ($CopyAppSettings -and $settingsStepReached)) { $rollbackExcludes += 'appsettings*.json' }
                if ($prodDbBackup) { $rollbackExcludes += $prodDbBackup }
                $rollbackXf = @()
                if ($rollbackExcludes.Count -gt 0) { $rollbackXf = @('/XF') + $rollbackExcludes }
                $rollbackXd = @('/XD', 'logs', 'config')
                if ($prodDbBackup) { $rollbackXd += $prodDbBackup }
                & robocopy $backup $prod '/MIR' @rollbackXf @rollbackXd '/NFL' '/NDL' '/NJH' '/NJS' '/R:2' '/W:1'
                $rollbackCopyAnswered = $true
                # As in Invoke-RobocopyChecked: only 0 to 7 are success; a negative code is a crash.
                if ($LASTEXITCODE -lt 0 -or $LASTEXITCODE -ge 8) {
                    throw "the rollback robocopy failed with exit code $LASTEXITCODE, so prod's binaries may be part old, part new"
                }
                $rollbackMirrorSucceeded = $true
                # robocopy skips a file whose size and last-write time match the backup's, and the copy
                # of dev's appsettings.json kept dev's time, so a dev file of the same size and time
                # would stay. When prod had the file at the start, the one file the settings step
                # replaced is copied back by name and its bytes compared with the backup's; a backup
                # copy that is not there, a copy that fails or bytes that differ leave the rollback not
                # complete. When prod had none, the mirror has removed the one this run created.
                if ($CopyAppSettings -and $settingsStepReached -and $settingsFileAtStart) {
                    $backupAppSettings = Join-Path $backup 'appsettings.json'
                    if (-not (Test-Path -LiteralPath $backupAppSettings -PathType Leaf)) {
                        throw "the backup's copy of prod's appsettings.json, $backupAppSettings, is not there, so prod's appsettings.json was not brought back and may hold dev's settings"
                    }
                    Copy-Item -LiteralPath $backupAppSettings -Destination $prodAppSettings -Force -ErrorAction Stop
                    if ((Get-FileHash -LiteralPath $backupAppSettings -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $prodAppSettings -Algorithm SHA256).Hash) {
                        throw "prod's appsettings.json, $prodAppSettings, does not match the backup's copy, $backupAppSettings, after it was copied back, so it may hold dev's settings"
                    }
                }
                $rollbackCopySucceeded = $true
            }
        } catch {
            $rollbackError = $_.Exception.Message
        }
        # The app reads this file at start; without it prod would start on other settings. It is
        # checked whatever the rollback copy answered, and whether or not one ran, so that a copy
        # that failed cannot hide a settings file that is gone. A check that fails is kept as such.
        if ($settingsFileAtStart) {
            try {
                if (-not (Test-Path -LiteralPath $prodAppSettings -PathType Leaf)) { $settingsMissingAtEnd = $true }
            } catch {
                $settingsCheckError = $_.Exception.Message
            }
        }
        # The rollback is complete only when its copy succeeded and the settings file, if it was there
        # at the start, is shown to be there still.
        if ($rollbackCopySucceeded) {
            if ($settingsMissingAtEnd) {
                $rollbackError = "prod's appsettings.json, $prodAppSettings, was a file when this promotion started and is not one now"
            } elseif ($settingsCheckError) {
                $rollbackError = $settingsCheckError
            } else {
                $rolledBack = $true
            }
        }
        if ($rollbackError) {
            try { Write-Host "  X  Rollback did not complete: $rollbackError" -ForegroundColor Red } catch { $null = $_ }
        }

        if ($rolledBack) {
            $dbNote = if (-not $prodDbBackup) {
                "There was no config database at $prodConfigDbPath when this promotion started, so none was backed up; the rollback does not touch the config database."
            } else {
                $dbState = Get-RecoveryPathState -Path $prodDbBackup -PathType Leaf
                if ($dbState -eq 'is there') {
                    "The config database ($prodConfigDbPath) was not changed by this promotion and is NOT restored by the rollback (it is shared with dev). A verified pre-promotion backup is at $prodDbBackup should you decide to restore it by hand - stop BOTH app pools first."
                } else {
                    "The config database ($prodConfigDbPath) was not changed by this promotion and is NOT restored by the rollback (it is shared with dev). Its verified pre-promotion backup was taken to $prodDbBackup, which $dbState."
                }
            }
            Write-Warn $dbNote
            Write-Ok "Rolled back prod binaries to pre-promotion state"
        }
    } else {
        Write-Warn "No backup available for automatic rollback. Restore manually."
    }
} finally {
    # This must always run, and it must never be the thing that throws: an exception raised in a
    # finally block replaces whatever was propagating, so a failed start would erase the promotion
    # and rollback verdict below. A failed start is kept and reported beside that verdict instead.
    # Prod is never left stopped by this script. A dry run plans the start. A real run starts prod
    # whenever it asked it to stop, however the promotion and its rollback ended - a rollback that
    # did not complete included: the pool then runs over its folder as it is, and the verdict says
    # what is known of that folder and how to put it right. A refusal before the stop starts nothing.
    # What is known of the pool afterwards. 'Started': IIS confirmed it. 'Failed': the start helper
    # saw the pool missing or not Started at its deadline. 'Unknown': anything else, a state that
    # could not be read among them - the pool may be running, so nothing may say it is down.
    $poolStartOutcome = $null
    try {
        if (-not $Apply -or $script:prodStopRequested) {
            Start-AppPoolChecked -Name $ProdAppPoolName
            if ($Apply) { $poolStartOutcome = 'Started' }
        }
    } catch {
        $poolStartError = $_.Exception.Message
        $poolStartOutcome = if ($poolStartError -like "App pool '*' does not exist, so it cannot be started*" -or $poolStartError -match "^App pool '.*' is '.*' after \d+ seconds, not Started") { 'Failed' } else { 'Unknown' }
        try { Write-Host "  X  Prod app pool did not start: $poolStartError" -ForegroundColor Red } catch { $null = $_ }
    }
}

if ($promotionFailed) {
    $verdict = if (-not $mirrorStarted) {
        "Promotion refused before anything was mirrored: $promotionError Prod's files are unchanged.$(if ($script:prodStopRequested -and -not $poolStartError) { ' Prod''s app pool was started again.' })"
    } elseif ($rolledBack) {
        # What the rollback restored and what it left: the settings files came back only when this run
        # had begun to replace them with dev's.
        $settingsSaid = if ($CopyAppSettings -and $settingsStepReached) {
            " Prod's settings files (appsettings*.json) were brought back from the backup too, undoing this run's copy of dev's."
        } else {
            " Prod's settings files (appsettings*.json) were left as they are."
        }
        if ($settingsStepReached -and -not $CopyAppSettings) {
            $backupSettings = "$backup\appsettings.json"
            $settingsSaid += " The settings step failed on prod's own appsettings.json, $prodAppSettings ($promotionError), which the rollback leaves as it is: if that file is not valid, prod will not start until it is corrected. The backup's copy, $backupSettings, which $(Get-RecoveryPathState -Path $backupSettings -PathType Leaf), is from before this promotion."
        }
        "Promotion failed and was rolled back: prod's binaries were restored from the backup folder $backup.$settingsSaid"
    } else {
        # What a recovery by hand must and must not mirror: what the rollback itself would have.
        # Each file and folder named is checked as this is written; Get-RecoveryPathState never throws.
        $settingsReplaced = $CopyAppSettings -and $settingsStepReached
        $backupState = Get-RecoveryPathState -Path $backup -PathType Container
        $devSettingsNote = if ($settingsReplaced) { " Prod's appsettings.json may hold dev's settings: this run had begun to replace it with dev's." } else { '' }
        $howToRecover = if ($backupState -eq 'is not there now') {
            "There is no backup folder at $backup to restore prod's files from.$devSettingsNote"
        } elseif ($backupState -eq 'could not be checked') {
            "The backup folder $backup could not be checked, so whether prod's files can be restored from it is not known.$devSettingsNote"
        } else {
            # A mirror, as the rollback's own: what differs is copied and what only the new build has is
            # removed, with the rollback's exclusions.
            $dbLeftOut = if (-not $prodDbBackup) {
                ' (no config database backup was taken)'
            } else {
                $dbState = Get-RecoveryPathState -Path $prodDbBackup -PathType Leaf
                ", and the config database backup $prodDbBackup, which $(if ($dbState -eq 'is there') { 'is there' } else { "was taken and $dbState" })"
            }
            $settingsNote = if ($settingsMissingAtEnd -and -not $settingsReplaced) {
                "Leave out its appsettings*.json files except appsettings.json, which prod is missing: put that one back as said below. This run did not change prod's other settings files, which may be newer."
            } elseif ($settingsReplaced) {
                "Include its appsettings*.json files: this run had begun to replace prod's settings with dev's.$(if (-not $settingsFileAtStart) { " Prod had no appsettings.json when this promotion started: remove the one this run created, $prodAppSettings." })"
            } else {
                "Leave out its appsettings*.json files too: this run did not change prod's, which may be newer."
            }
            "To put prod right by hand, first make sure app pool '$ProdAppPoolName' is stopped (its files are in use while it runs), then make prod's folder $prod match the backup folder $backup, which is there, as a mirror does: copy what differs and remove the files this promotion added. Leave out its logs and config folders$dbLeftOut. $settingsNote Start the pool again straight after."
        }
        $why = if ($rollbackError) { ": $rollbackError" } else { '' }
        # Prod's appsettings.json, checked whatever the copies did. A copy of it is named only where
        # the script can show one: the backup folder holds prod's file from before the mirror.
        $settingsSaid = ''
        if ($settingsMissingAtEnd -or $settingsCheckError) {
            $backupSettings = "$backup\appsettings.json"
            $backupSettingsState = Get-RecoveryPathState -Path $backupSettings -PathType Leaf
            $copySaid = if ($backupSettingsState -eq 'is there') {
                "A copy from before this promotion is at $backupSettings; it may be older than the last edit to prod's file."
            } elseif ($backupSettingsState -eq 'is not there now') {
                "This script holds no copy of it: $backupSettings is not there now."
            } else {
                "This script cannot show that it holds a copy of it: $backupSettings could not be checked."
            }
            # The same whatever the start of the pool answered: the pool's state is said apart.
            $putBack = "put it back from the latest known-good production file, then recycle app pool '$ProdAppPoolName' if it is running, start it if it is stopped, or check its state in IIS first if that is unknown."
            $settingsSaid = if ($settingsMissingAtEnd) {
                " Prod's appsettings.json, $prodAppSettings, is missing: $putBack $copySaid"
            } else {
                " Whether prod's appsettings.json, $prodAppSettings, is still there could not be checked ($settingsCheckError): verify that it is. If it is missing, $putBack $copySaid"
            }
        }
        # What this run is known to have done to prod's folder, and so whether a copy by hand is needed.
        $folderSaid = if ($rollbackCopySucceeded) {
            "The rollback's copy completed, so the old build was restored to prod's folder $prod, but its appsettings.json is $(if ($settingsMissingAtEnd) { 'missing' } else { 'unverified' })."
        } elseif ($rollbackMirrorSucceeded) {
            # Only the copy back of prod's appsettings.json failed. A mirror by hand could skip that
            # file again, so it is named to be copied on its own.
            $backupSettings = "$backup\appsettings.json"
            $backupSettingsState = Get-RecoveryPathState -Path $backupSettings -PathType Leaf
            $restoreBy = if ($backupSettingsState -eq 'is there') { "copy $backupSettings over it by name (a plain copy, not a mirror, which can skip it again)" } else { "$backupSettings $backupSettingsState, so put it back from the latest known-good production file" }
            "The rollback's mirror completed, so the old build was restored to prod's folder $prod, but prod's appsettings.json, $prodAppSettings, could not be brought back from the backup and may hold dev's settings: $restoreBy, then recycle app pool '$ProdAppPoolName' if it is running, start it if it is stopped, or check its state in IIS first if that is unknown."
        } elseif ($mirrorNotLaunched -and -not $rollbackCopyAnswered) {
            "This run changed nothing in prod's folder ${prod}: the mirror's copy could not be launched, and no rollback copy ran. Nothing needs to be copied back."
        } else {
            "Prod's folder $prod may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete. $howToRecover"
        }
        # Said only when IIS confirmed the start, and no more than that: a started pool does not show
        # that the application loads. A start that failed or could not be confirmed is said after this
        # verdict, with its error.
        $poolSaid = if ($poolStartOutcome -eq 'Started') { " IIS reports app pool '$ProdAppPoolName' started again; that does not show that the application loads from prod's folder." } else { '' }
        "Promotion failed and automatic rollback did not complete$why. $folderSaid$settingsSaid$poolSaid"
    }

    # Both facts, not whichever threw last.
    if ($poolStartOutcome -eq 'Failed') {
        $verdict += " The prod app pool is also NOT running ($poolStartError) - prod is DOWN until it is started by hand."
    } elseif ($poolStartOutcome -eq 'Unknown') {
        $verdict += " The prod app pool's state is also UNKNOWN: its start was asked for and could not be confirmed ($poolStartError). Check it in IIS and start it if it is not running."
    }

    throw $verdict
}

# A38: the case the old shape could not report at all - the promotion worked, the files are
# in place, and the application is down.
if ($poolStartOutcome -eq 'Failed') {
    throw "Promotion completed and prod now holds the new binaries, but the app pool did not start ($poolStartError). Prod is DOWN until it is started by hand. Backup: $backup"
}
if ($poolStartOutcome -eq 'Unknown') {
    throw "Promotion completed and prod now holds the new binaries, but the app pool's start could not be confirmed ($poolStartError). Its state is UNKNOWN: check it in IIS and start it if it is not running. Backup: $backup"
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

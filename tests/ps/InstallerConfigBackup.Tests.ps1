<#
Audit finding A36: the generic installer upgraded an instance - mirroring new binaries over
it - without ever snapshotting the config database those binaries may migrate on first start.

These are source guards, and the reason is worth stating rather than glossing: the backup is
a dozen lines of inline script inside a 790-line installer that needs IIS, a build and a real
database to run. Extracting it into a function purely so a test could call it would move the
ordering question - which is the actual finding - out of the place the ordering has to hold.

So what is pinned here is ORDER and FATALITY, read from the source. The backup mechanism
itself is already covered behaviourally by SqliteConfigBackup.Tests.ps1 against the real
built app and a real database; this suite does not re-test it.
#>

Set-StrictMode -Version Latest

BeforeAll {
    $script:InstallerPath = Join-Path $PSScriptRoot '..\..\tools\Install-ExchangeAdminWeb.ps1'
    $script:Installer = Get-Content $script:InstallerPath -Raw
}

Describe 'A36: the pre-upgrade config database backup' {

    It 'backs up before the new binaries are mirrored' {
        # THE FINDING. A snapshot taken after the binaries land is not a snapshot of the
        # state they are about to migrate.
        $backupAt = $script:Installer.IndexOf('Back up the config database before upgrading')
        $mirrorAt = $script:Installer.IndexOf('Invoke-RobocopyChecked -Description "Deploy application files"')

        $backupAt | Should -BeGreaterThan 0
        $mirrorAt | Should -BeGreaterThan 0
        $backupAt | Should -BeLessThan $mirrorAt
    }

    It 'backs up before the app pool is stopped, so a failure aborts before anything is touched' {
        $backupAt = $script:Installer.IndexOf('Back up the config database before upgrading')
        $stopAt = $script:Installer.IndexOf('Stop app pool $AppPoolName and confirm it stopped')

        $backupAt | Should -BeLessThan $stopAt
    }

    It 'treats a missing app binary as fatal, not as a warning' {
        # The whole point of the backup is the upgrade that goes wrong. Warning and
        # proceeding would reproduce the finding with extra output. The action-mode resolve
        # (no -PlanOnly) is the one that throws naming the missing file; the backup then runs
        # the tool from the same staging folder.
        $script:Installer | Should -Match 'Resolve-ConfigDbTool -AppPath \$stagingPath(?! -PlanOnly)'
        $script:Installer | Should -Match 'Backup-SqliteConfigDb -DbPath \$existingDb -DestDir \$backupDir -Timestamp \$backupStamp -AppPath \$stagingPath'
        $script:Installer | Should -Not -Match 'Assert-Sqlite3Available'
    }

    It 'checks the published build for the app binary before deciding whether there is a database to back up' {
        # cdt-2. The action-mode resolve used to sit below the "nothing to back up" return,
        # so a fresh install with no ExchangeAdminWeb.dll in staging mirrored it anyway. The
        # no-database path skips the backup, not the payload check.
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        @($errors).Count | Should -Be 0

        $commands = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)
        $actionResolves = @($commands | Where-Object {
                $_.GetCommandName() -eq 'Resolve-ConfigDbTool' -and
                $_.Extent.Text -match '-AppPath \$stagingPath' -and
                $_.Extent.Text -notmatch '-PlanOnly'
            })
        $actionResolves.Count | Should -Be 1 -Because 'one action-mode resolve from staging, reused by the whole run'
        $resolve = $actionResolves[0]

        $publish = @($commands | Where-Object {
                $_.GetCommandName() -eq 'Invoke-PlanOrAction' -and $_.Extent.Text -like '*"dotnet publish to staging*'
            })
        $backup = @($commands | Where-Object {
                $_.GetCommandName() -eq 'Invoke-PlanOrAction' -and $_.Extent.Text -like '*"Back up the config database before upgrading*'
            })
        $skipIf = @($ast.FindAll({
                    param($n)
                    $n -is [System.Management.Automation.Language.IfStatementAst] -and
                    $n.Clauses[0].Item1.Extent.Text -eq '$SkipConfigBackup'
                }, $true))
        $publish.Count | Should -Be 1
        $backup.Count | Should -Be 1
        $skipIf.Count | Should -Be 1

        # After publish has finished, before the backup/skip decision begins.
        $resolve.Extent.StartOffset | Should -BeGreaterThan $publish[0].Extent.EndOffset
        $resolve.Extent.StartOffset | Should -BeLessThan $skipIf[0].Extent.StartOffset

        # Not nested in the backup step, so neither its no-database return nor -SkipConfigBackup
        # can bypass it.
        $parent = $resolve.Parent
        while ($parent) {
            $parent | Should -Not -Be $backup[0]
            $parent | Should -Not -Be $skipIf[0]
            $parent = $parent.Parent
        }

        # Invariant 4: the new step is an Invoke-PlanOrAction step, so -PlanOnly runs nothing.
        $wrapper = $resolve.Parent
        while ($wrapper -and -not ($wrapper -is [System.Management.Automation.Language.CommandAst])) {
            $wrapper = $wrapper.Parent
        }
        $wrapper | Should -Not -BeNullOrEmpty
        $wrapper.GetCommandName() | Should -Be 'Invoke-PlanOrAction'
    }

    It 'prints the intended tool path in plan mode without requiring it to exist' {
        # AC7: plan mode runs before publish, so the staging folder does not exist yet.
        $script:Installer | Should -Match '\$configDbToolPlan = Resolve-ConfigDbTool -AppPath \$stagingPath -PlanOnly'
        $script:Installer | Should -Match 'Invoke-PlanOrAction "Back up the config database before upgrading \(via \$\(\$configDbToolPlan\.Summary\)'
    }

    It 'resolves the database the way the app does, honouring ConfigStore:Path' {
        # A shared database lives outside the publish folder. Backing up
        # <PublishPath>\config\exchangeadmin.db unconditionally would snapshot the wrong
        # file, or nothing at all, and report success.
        $script:Installer | Should -Match 'Resolve-ConfigDbPath -PublishPath \$PublishPath'
    }

    It 'refuses when ConfigStore:Path names a database that is not there' {
        # Review of aud-a36. A missing file with the key SET is not a fresh install - it is
        # a broken instance. The app refuses to start against a configured database it did
        # not find and never creates one, so proceeding mirrors new binaries over something
        # that cannot start, with no snapshot, and reports success.
        #
        # Matched as condition-plus-Write-Fail: asserting the message alone would pass with
        # the branch dead. Since cdt-11 the key comes from the plan decided before the
        # appsettings.json write, not from a re-read of the file (pinned by the cdt-11 tests).
        $script:Installer | Should -Match '\$configuredDbPath = \$configStorePlan\.Path'
        $script:Installer | Should -Match '(?s)if \(\$configuredDbPath\) \{\s*Write-Fail'

        # The refusal must precede the harmless "nothing to back up" exit, or it never runs.
        $failAt = $script:Installer.IndexOf('if ($configuredDbPath) {')
        $okAt = $script:Installer.IndexOf('No existing config database at')
        $failAt | Should -BeGreaterThan 0
        $failAt | Should -BeLessThan $okAt
    }

    It 'tells a dry run that -SkipConfigBackup means no snapshot' {
        # Review of aud-a36: the skip was decided inside the action block, so -PlanOnly
        # printed a backup step it would not perform and an operator could approve a plan
        # believing a snapshot was coming.
        $script:Installer | Should -Match '(?s)if \(\$SkipConfigBackup\) \{\s*if \(\$PlanOnly\) \{\s*Write-Plan'
        $script:Installer | Should -Match 'SKIP the config database backup entirely'
    }

    It 'narrows the publish ACL only when asked, and keeps Modify where the app writes' {
        # Operational hardening (lower-priority Wave 4). Opt-in deliberately: a permission
        # reduction that cannot be validated from a build machine must not reach every
        # installation silently - it would fail only after a pool restart, in an
        # environment nobody connects to the deploy.
        $script:Installer | Should -Match '\[switch\]\$NarrowPublishAcl'
        $script:Installer | Should -Match 'if \(\$NarrowPublishAcl\) \{ "\(OI\)\(CI\)RX" \} else \{ "\(OI\)\(CI\)M" \}'

        # The publish root is the ONLY path that narrows. logs, config and the shared
        # config directory are where the app actually writes.
        $script:Installer | Should -Match 'Set-DirectoryAcl -Path \$LogRoot -Identity \$appPoolIdentity -Rights "\(OI\)\(CI\)M"'
        $script:Installer | Should -Match 'Set-DirectoryAcl -Path \$configDir -Identity \$appPoolIdentity -Rights "\(OI\)\(CI\)M"'
    }

    It 'makes skipping the snapshot an explicit switch' {
        $script:Installer | Should -Match '\[switch\]\$SkipConfigBackup'
        $script:Installer | Should -Match 'if \(\$SkipConfigBackup\)'
    }

    It 'supports -PlanOnly like every other step' {
        # Architectural Invariant 4.
        $script:Installer | Should -Match 'Invoke-PlanOrAction "Back up the config database before upgrading[ "]'
    }
}

Describe 'A36: the installer no longer claims it cannot touch SQLite' {

    It 'has dropped the stale "does not speak SQLite" claim' {
        # Drift: the sentence was true until this finding was fixed. Leaving it would tell
        # the next reader the opposite of what the code does.
        $script:Installer | Should -Not -Match 'it does not speak SQLite or couple to'
    }

    It 'still states the standalone and environment-neutral position' {
        # The claim was narrowed, not deleted - the invariant it describes still holds.
        $script:Installer | Should -Match 'environment-neutral and standalone'
    }
}

Describe 'cdt-11: ConfigStore:Path survives -RegenerateAppSettings, and the backup snapshots the database decided before the write' {
    # -RegenerateAppSettings rebuilt appsettings.json from parameters alone, so an omitted
    # -ConfigStorePath silently dropped the key that names a shared database, and the backup then
    # re-read the rewritten file and snapshotted the stale per-instance copy. Unlike the A36 guards
    # above, these drive the installer's own functions (lifted by AST) against real files, then pin
    # by AST where the script calls them.

    BeforeAll {
        Import-Module (Join-Path $PSScriptRoot '..\..\tools\SqliteConfigBackup.psm1') -Force
        $tokens = $null
        $errors = $null
        $script:InstallerAst = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        foreach ($name in 'Write-Ok', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction', 'Write-AppSettings', 'Get-PlatformTokenUrlNotAppliedWarning', 'New-AppSettingsObject', 'Resolve-ConfigStorePlan') {
            $fn = $script:InstallerAst.Find({
                    param($n)
                    $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name
                }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }

        # What the lifted functions read from the installer's script scope (each It sets
        # $script:RegenerateAppSettings itself).
        $script:PlanOnly = $false
        $script:CertSubject = ''; $script:SmtpHost = 'localhost'; $script:SmtpPort = 25; $script:SmtpUseSsl = $false
        $script:FromAddress = 'a@example.test'; $script:FromName = 'x'; $script:AdminNotificationEmail = 'a@example.test'
        $script:DelineaUrl = ''; $script:DelineaCredentialTarget = 'Delinea_Client'; $script:OnPremExchangeServerUri = ''
        $script:ContactEmail = 'a@example.test'; $script:PublicBaseUrl = ''

        function Initialize-TestInstance {
            # A publish folder and, optionally, an existing appsettings.json naming $Key. The two
            # database paths need not exist: nothing here opens them.
            param([string]$Key, [switch]$NoAppSettings, [switch]$Malformed)
            $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt11_' + [guid]::NewGuid().ToString('N'))
            $publish = Join-Path $root 'publish'
            New-Item -ItemType Directory -Path (Join-Path $publish 'config') -Force | Out-Null
            $appSettings = Join-Path $publish 'appsettings.json'
            if ($Malformed) {
                Set-Content -LiteralPath $appSettings -Encoding UTF8 -Value '{ "ConfigStore": { "Path": '
            } elseif (-not $NoAppSettings) {
                $json = [ordered]@{ Legacy = 1; AllowedHosts = 'old' }
                if ($Key) { $json['ConfigStore'] = [ordered]@{ Path = $Key } }
                Set-Content -LiteralPath $appSettings -Encoding UTF8 -Value ($json | ConvertTo-Json -Depth 5)
            }
            return [pscustomobject]@{
                Root        = $root
                Publish     = $publish
                AppSettings = $appSettings
                Default     = Join-Path (Join-Path $publish 'config') 'exchangeadmin.db'
            }
        }

        function Invoke-InstallerWrite {
            # The installer's own call, with the plan's path, exactly as the script makes it.
            param($Instance, $Plan)
            Write-AppSettings -Path $Instance.AppSettings -Settings (New-AppSettingsObject `
                    -Name 'n' -BasePath '/x' -LogPath 'C:\logs' `
                    -SecurityAllowedGroups @('CONTOSO\g') -SecurityAdminGroups @('CONTOSO\g') `
                    -ConfigStorePath $Plan.Path)
        }

        function Get-NamedArgument {
            param($Command, [string]$Name)
            $elements = $Command.CommandElements
            for ($i = 1; $i -lt $elements.Count; $i++) {
                $element = $elements[$i]
                if ($element -is [System.Management.Automation.Language.CommandParameterAst] -and $element.ParameterName -eq $Name) {
                    if ($null -ne $element.Argument) { return $element.Argument.Extent.Text }
                    if ($i + 1 -lt $elements.Count) { return $elements[$i + 1].Extent.Text }
                }
            }
            return $null
        }

        $script:Shared = 'D:\shared\config\exchangeadmin.db'
        $script:Other = 'E:\elsewhere\config\exchangeadmin.db'
    }

    It 'keeps the existing key when -RegenerateAppSettings is passed without -ConfigStorePath' {
        $t = Initialize-TestInstance -Key $script:Shared
        try {
            $script:RegenerateAppSettings = $true
            $plan = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath '' -RegenerateAppSettings $true
            $plan.Source | Should -BeExactly 'Existing'
            $plan.Path | Should -BeExactly $script:Shared
            $plan.DbPath | Should -BeExactly $script:Shared -Because 'the backup must snapshot the shared database, not the stale per-instance copy'
            $plan.WritesAppSettings | Should -BeTrue
            $plan.Summary | Should -BeExactly "$($script:Shared) (shared, ConfigStore:Path kept from the existing appsettings.json)"

            Invoke-InstallerWrite -Instance $t -Plan $plan
            Get-ConfigStorePathSetting -PublishPath $t.Publish | Should -BeExactly $script:Shared
            $names = @((Get-Content -LiteralPath $t.AppSettings -Raw | ConvertFrom-Json).PSObject.Properties.Name)
            $names | Should -Contain 'Serilog' -Because 'every other value is still regenerated'
            $names | Should -Not -Contain 'Legacy' -Because 'only the key is carried over'
            @(Get-ChildItem -LiteralPath $t.Publish -Filter 'appsettings.json.bak.*').Count | Should -Be 1
        } finally {
            Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'lets a supplied -ConfigStorePath win when the file is written' {
        # Over a file with no key to replace. A supplied path that differs from an existing key is
        # refused since cdt-29 (its context below).
        $t = Initialize-TestInstance
        try {
            $script:RegenerateAppSettings = $true
            $plan = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Other -RegenerateAppSettings $true
            $plan.Source | Should -BeExactly 'Supplied'
            $plan.Path | Should -BeExactly $script:Other
            $plan.DbPath | Should -BeExactly $script:Other -Because 'the new binaries open, and may migrate, the supplied database'
            Invoke-InstallerWrite -Instance $t -Plan $plan
            Get-ConfigStorePathSetting -PublishPath $t.Publish | Should -BeExactly $script:Other
        } finally {
            Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'writes no key, and backs up the per-instance database, when there is none to keep and none supplied' {
        $t = Initialize-TestInstance
        try {
            $script:RegenerateAppSettings = $true
            $plan = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath '' -RegenerateAppSettings $true
            $plan.Source | Should -BeExactly 'None'
            $plan.Path | Should -BeNullOrEmpty
            $plan.DbPath | Should -BeExactly $t.Default
            $plan.Summary | Should -BeExactly "$($t.Default) (this instance only)"
            Invoke-InstallerWrite -Instance $t -Plan $plan
            Get-ConfigStorePathSetting -PublishPath $t.Publish | Should -BeNullOrEmpty
            @((Get-Content -LiteralPath $t.AppSettings -Raw | ConvertFrom-Json).PSObject.Properties.Name) | Should -Not -Contain 'ConfigStore'
        } finally {
            Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'on a fresh install writes the supplied key, or none' {
        $t = Initialize-TestInstance -NoAppSettings
        try {
            $script:RegenerateAppSettings = $false
            $none = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath '' -RegenerateAppSettings $false
            $none.Source | Should -BeExactly 'None'
            $none.WritesAppSettings | Should -BeTrue -Because 'there is no file to keep'
            $none.DbPath | Should -BeExactly $t.Default

            $supplied = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Shared -RegenerateAppSettings $false
            $supplied.Source | Should -BeExactly 'Supplied'
            Invoke-InstallerWrite -Instance $t -Plan $supplied
            Get-ConfigStorePathSetting -PublishPath $t.Publish | Should -BeExactly $script:Shared
        } finally {
            Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'leaves a kept file untouched, and its own key is the database the plan reports' {
        $t = Initialize-TestInstance -Key $script:Shared
        try {
            $script:RegenerateAppSettings = $false
            $bytes = [System.IO.File]::ReadAllBytes($t.AppSettings)
            $plan = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath '' -RegenerateAppSettings $false
            $plan.Source | Should -BeExactly 'Existing'
            $plan.WritesAppSettings | Should -BeFalse
            $plan.DbPath | Should -BeExactly $script:Shared
            Invoke-InstallerWrite -Instance $t -Plan $plan
            [System.IO.File]::ReadAllBytes($t.AppSettings) | Should -Be $bytes -Because 'the file is preserved byte for byte'

            # A supplied path is not written into a kept file. It used to be dropped silently (the
            # kept key won); since cdt-20 it is refused, and since cdt-29 a path that differs from the
            # key the file names is refused as a move to another database - see the contexts below.
            { Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Other -RegenerateAppSettings $false } |
                Should -Throw -ExpectedMessage '*a different config database*'
        } finally {
            Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'stops on an appsettings.json it cannot parse, before writing anything' {
        $t = Initialize-TestInstance -Malformed
        try {
            $bytes = [System.IO.File]::ReadAllBytes($t.AppSettings)
            { Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath '' -RegenerateAppSettings $true } | Should -Throw
            [System.IO.File]::ReadAllBytes($t.AppSettings) | Should -Be $bytes
        } finally {
            Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    Context 'cdt-20: a supplied -ConfigStorePath that a kept appsettings.json would not carry is refused' {
        # Without -RegenerateAppSettings an existing appsettings.json is kept as it is, so a supplied
        # -ConfigStorePath never reached it: the run validated it, ACLed its folder and completed,
        # and the instance kept its own database.

        It 'refuses it when the kept file names no key' {
            $t = Initialize-TestInstance
            try {
                $err = $null
                try { Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Shared -RegenerateAppSettings $false } catch { $err = $_ }
                $err | Should -Not -BeNullOrEmpty -Because 'an instruction the run would not carry out must not pass silently'
                foreach ($text in "-ConfigStorePath $($script:Shared) was given", 'names no ConfigStore:Path', 'would not take effect', '-RegenerateAppSettings', 'Move-ConfigDbToShared.ps1', 'Nothing was changed') {
                    "$err" | Should -BeLike "*$text*"
                }
            } finally {
                Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        It 'refuses it when the kept file names a different key, naming both' {
            $t = Initialize-TestInstance -Key $script:Shared
            try {
                $err = $null
                try { Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Other -RegenerateAppSettings $false } catch { $err = $_ }
                $err | Should -Not -BeNullOrEmpty
                "$err" | Should -BeLike "*-ConfigStorePath $($script:Other) was given*"
                "$err" | Should -BeLike "*names ConfigStore:Path = $($script:Shared),*"
            } finally {
                Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        It 'accepts the key the kept file already names, however it is cased' {
            $t = Initialize-TestInstance -Key $script:Shared
            try {
                $plan = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Shared.ToUpperInvariant() -RegenerateAppSettings $false
                $plan.Source | Should -BeExactly 'Existing'
                $plan.Path | Should -BeExactly $script:Shared -Because 'the kept file is what the instance opens'
            } finally {
                Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    Context 'cdt-29: a supplied -ConfigStorePath never replaces the key an existing appsettings.json names' {
        # -RegenerateAppSettings -ConfigStorePath B over a file naming shared database A rewrote it to
        # name B: the instance moved to another authorization and settings store, its shared-folder
        # grant and its pre-upgrade backup followed B, and nothing said so.

        It 'refuses a different database, with or without -RegenerateAppSettings, naming both and the cutover, before anything is written' {
            foreach ($regenerate in $true, $false) {
                $t = Initialize-TestInstance -Key $script:Shared
                try {
                    $script:RegenerateAppSettings = $regenerate
                    $bytes = [System.IO.File]::ReadAllBytes($t.AppSettings)
                    $err = $null
                    try { Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Other -RegenerateAppSettings $regenerate } catch { $err = $_ }
                    $err | Should -Not -BeNullOrEmpty -Because "a different database must not replace the existing key (-RegenerateAppSettings: $regenerate)"
                    foreach ($text in "-ConfigStorePath $($script:Other) was given", "names ConfigStore:Path = $($script:Shared), a different config database", 'with or without -RegenerateAppSettings', 'tools\Move-ConfigDbToShared.ps1', 'the only sanctioned way', "with -ConfigStorePath $($script:Shared).", 'Nothing was changed') {
                        "$err" | Should -BeLike "*$text*"
                    }
                    [System.IO.File]::ReadAllBytes($t.AppSettings) | Should -Be $bytes -Because 'the refusal comes before anything is written'
                } finally {
                    Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
        }

        It 'accepts the existing key restated, however it is cased, and writes the same database' {
            $t = Initialize-TestInstance -Key $script:Shared
            try {
                $script:RegenerateAppSettings = $true
                $plan = Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Shared.ToUpperInvariant() -RegenerateAppSettings $true
                [string]::Equals($plan.DbPath, $script:Shared, [System.StringComparison]::OrdinalIgnoreCase) | Should -BeTrue -Because 'the same file, however it is spelled'
                Invoke-InstallerWrite -Instance $t -Plan $plan
                [string]::Equals((Get-ConfigStorePathSetting -PublishPath $t.Publish), $script:Shared, [System.StringComparison]::OrdinalIgnoreCase) | Should -BeTrue
            } finally {
                Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        It 'still takes a supplied path when there is no key to replace (the first configuration)' {
            $keyless = Initialize-TestInstance
            $fresh = Initialize-TestInstance -NoAppSettings
            try {
                $script:RegenerateAppSettings = $true
                $plan = Resolve-ConfigStorePlan -PublishPath $keyless.Publish -SuppliedPath $script:Other -RegenerateAppSettings $true
                $plan.Source | Should -BeExactly 'Supplied'
                $plan.DbPath | Should -BeExactly $script:Other
                $script:RegenerateAppSettings = $false
                $plan = Resolve-ConfigStorePlan -PublishPath $fresh.Publish -SuppliedPath $script:Other -RegenerateAppSettings $false
                $plan.Source | Should -BeExactly 'Supplied' -Because 'a fresh install has no key to replace'
            } finally {
                Remove-Item -LiteralPath $keyless.Root, $fresh.Root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        It 'in plan mode prints the refusal as a PLAN line, then stops as the real run does' {
            $t = Initialize-TestInstance -Key $script:Shared
            $script:PlanOnly = $true
            try {
                $script:cdt29Err = $null
                $said = @(& {
                        try { Resolve-ConfigStorePlan -PublishPath $t.Publish -SuppliedPath $script:Other -RegenerateAppSettings $true }
                        catch { $script:cdt29Err = $_ }
                    } 6>&1 | ForEach-Object { "$_" })
                $script:cdt29Err | Should -Not -BeNullOrEmpty -Because 'a plan must not carry on past a refusal'
                $lines = @($said | Where-Object { $_ -like 'PLAN REFUSED: *' })
                $lines.Count | Should -Be 1 -Because 'the plan says the real run refuses here'
                $lines[0] | Should -BeLike "*-ConfigStorePath $($script:Other) was given*names ConfigStore:Path = $($script:Shared), a different config database*"
            } finally {
                $script:PlanOnly = $false
                Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }

        It 'a -PlanOnly run naming a different database prints the refusal and creates nothing (Windows PowerShell 5.1)' {
            $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt29_' + [guid]::NewGuid().ToString('N'))
            $publish = Join-Path $root 'publish'
            New-Item -ItemType Directory -Path (Join-Path $publish 'config'), (Join-Path $root 'a'), (Join-Path $root 'b') -Force | Out-Null
            $a = Join-Path $root 'a\exchangeadmin.db'
            $b = Join-Path $root 'b\exchangeadmin.db'
            Set-Content -LiteralPath $a -Value 'database A' -Encoding ascii
            Set-Content -LiteralPath $b -Value 'database B' -Encoding ascii
            Set-Content -LiteralPath (Join-Path $publish 'appsettings.json') -Encoding UTF8 -Value (@{ AllowedHosts = '*'; ConfigStore = @{ Path = $a } } | ConvertTo-Json -Depth 5)
            $alias = 'cdt29' + [guid]::NewGuid().ToString('N').Substring(0, 12)
            $snapshot = {
                param($Root)
                @(Get-ChildItem -LiteralPath $Root -Recurse -Force | Sort-Object FullName | ForEach-Object {
                        if ($_.PSIsContainer) { '{0}|dir' -f $_.FullName.Substring($Root.Length) }
                        else { '{0}|{1}|{2}' -f $_.FullName.Substring($Root.Length), $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
                    }) -join "`n"
            }
            try {
                $before = & $snapshot $root
                $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Resolve-Path $script:InstallerPath).Path `
                    -PlanOnly -NonInteractive -RegenerateAppSettings -ConfigStorePath $b -PublishPath $publish -LogRoot (Join-Path $root 'logs') `
                    -AppAlias $alias -AppPoolName $alias -AdminGroups 'CONTOSO\Exchange Admins' 2>&1
                $exitCode = $LASTEXITCODE
                $text = @($out | ForEach-Object { "$_" }) -join "`n"
                $exitCode | Should -Not -Be 0 -Because 'a plan must not complete over a run that would be refused'
                # Windows PowerShell wraps an error at the console width; compare with whitespace removed.
                $flat = $text -replace '\s+', ''
                $flat | Should -Match ([regex]::Escape(("PLAN REFUSED: -ConfigStorePath $b was given" -replace '\s+', '')))
                $flat | Should -Match ([regex]::Escape(("names ConfigStore:Path = $a, a different config database" -replace '\s+', '')))
                $text | Should -Not -Match 'Plan only\. No changes were made\.'
                & $snapshot $root | Should -BeExactly $before -Because 'the refusal comes before anything is written'
            } finally {
                Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    It 'decides it once, at script level, before anything changes, and nothing re-reads the key from disk (AST)' {
        $ast = $script:InstallerAst
        $commands = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true))
        $functions = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true))
        $inFunction = {
            param($node)
            foreach ($f in $functions) {
                if ($node.Extent.StartOffset -ge $f.Extent.StartOffset -and $node.Extent.EndOffset -le $f.Extent.EndOffset) { return $f.Name }
            }
            return $null
        }

        $resolves = @($commands | Where-Object { $_.GetCommandName() -eq 'Resolve-ConfigStorePlan' })
        $resolves.Count | Should -Be 1 -Because 'the decision is made once'
        $assignment = $resolves[0].Parent.Parent
        $assignment | Should -BeOfType ([System.Management.Automation.Language.AssignmentStatementAst])
        $assignment.Extent.Text | Should -BeExactly '$configStorePlan = Resolve-ConfigStorePlan -PublishPath $PublishPath -SuppliedPath $ConfigStorePath -RegenerateAppSettings $RegenerateAppSettings.IsPresent'
        $assignment.Parent | Should -BeOfType ([System.Management.Automation.Language.NamedBlockAst]) -Because 'a top-level statement runs on every path'
        [object]::ReferenceEquals($assignment.Parent.Parent, $ast) | Should -BeTrue

        $import = @($commands | Where-Object { $_.GetCommandName() -eq 'Import-Module' -and $_.Extent.Text -like '*SqliteConfigBackup.psm1*' })
        $import.Count | Should -Be 1
        $import[0].Extent.EndOffset | Should -BeLessThan $assignment.Extent.StartOffset -Because 'the reader must be loaded first'
        # The script-level check (New-AppSettingsObject tests the same condition for its own use).
        $validation = @($ast.FindAll({
                    param($n)
                    $n -is [System.Management.Automation.Language.IfStatementAst] -and
                    $n.Clauses[0].Item1.Extent.Text -eq '-not [string]::IsNullOrWhiteSpace($ConfigStorePath)'
                }, $true) | Where-Object { -not (& $inFunction $_) })
        $validation.Count | Should -Be 1
        $validation[0].Extent.EndOffset | Should -BeLessThan $assignment.Extent.StartOffset -Because 'the supplied path is validated and made absolute first'

        $stateChanges = @($commands | Where-Object {
                $_.GetCommandName() -in @('Invoke-PlanOrAction', 'Set-DirectoryAcl', 'Write-AppSettings', 'Write-JsonFileIfMissing', 'Invoke-RobocopyChecked', 'Write-DeploymentManifest', 'Remove-Item', 'New-Item', 'Set-Content', 'Copy-Item') -and
                -not (& $inFunction $_)
            })
        $stateChanges.Count | Should -BeGreaterThan 5
        $firstChange = ($stateChanges | ForEach-Object { $_.Extent.StartOffset } | Measure-Object -Minimum).Minimum
        $assignment.Extent.EndOffset | Should -BeLessThan $firstChange -Because 'it is decided before anything is changed or written'
        $banner = @($commands | Where-Object { $_.GetCommandName() -eq 'Write-Host' -and $_.Extent.Text -like '*Config DB*' })
        $banner.Count | Should -Be 1
        $banner[0].Extent.Text | Should -BeExactly 'Write-Host "  Config DB   : $($configStorePlan.Summary)" -ForegroundColor DarkGray'
        $banner[0].Extent.StartOffset | Should -BeGreaterThan $assignment.Extent.EndOffset

        $writes = @($commands | Where-Object { $_.GetCommandName() -eq 'Write-AppSettings' -and -not (& $inFunction $_) })
        $writes.Count | Should -Be 1
        $generate = @($writes[0].FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'New-AppSettingsObject' }, $true))
        $generate.Count | Should -Be 1
        Get-NamedArgument $generate[0] 'ConfigStorePath' | Should -BeExactly '$configStorePlan.Path' -Because 'the write carries the decided key'

        $readers = @($commands | Where-Object { $_.GetCommandName() -in @('Get-ConfigStorePathSetting', 'Resolve-ConfigDbPath') })
        $readers.Count | Should -BeGreaterThan 0
        foreach ($reader in $readers) {
            & $inFunction $reader | Should -BeExactly 'Resolve-ConfigStorePlan' -Because "line $($reader.Extent.StartLineNumber) would re-read ConfigStore:Path from a file this run may have rewritten"
        }

        $backup = @($commands | Where-Object { $_.GetCommandName() -eq 'Invoke-PlanOrAction' -and $_.Extent.Text -like '*"Back up the config database before upgrading*' })
        $backup.Count | Should -Be 1
        $backup[0].Extent.Text | Should -Match ([regex]::Escape('$existingDb = $configStorePlan.DbPath'))
        $backup[0].Extent.Text | Should -Match ([regex]::Escape('$configuredDbPath = $configStorePlan.Path'))
        $snapshots = @($backup[0].FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Backup-SqliteConfigDb' }, $true))
        $snapshots.Count | Should -Be 1
        Get-NamedArgument $snapshots[0] 'DbPath' | Should -BeExactly '$existingDb'
        foreach ($name in 'existingDb', 'configuredDbPath') {
            @($ast.FindAll({
                        param($n)
                        $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                        $n.Left -is [System.Management.Automation.Language.VariableExpressionAst] -and
                        $n.Left.VariablePath.UserPath -eq $name
                    }, $true)).Count | Should -Be 1 -Because "`$$name is set once, from the plan"
        }
    }

    It 'a -PlanOnly run prints the kept key and creates nothing (Windows PowerShell 5.1, the installer runtime)' {
        $t = Initialize-TestInstance -Key 'placeholder'
        # A real file, so the plan sees an instance that could run.
        $shared = Join-Path $t.Root 'shared\exchangeadmin.db'
        New-Item -ItemType Directory -Path (Split-Path -Parent $shared) -Force | Out-Null
        Set-Content -LiteralPath $shared -Value 'placeholder' -Encoding ascii
        Set-Content -LiteralPath $t.AppSettings -Encoding UTF8 -Value (@{ AllowedHosts = '*'; ConfigStore = @{ Path = $shared } } | ConvertTo-Json -Depth 5)
        $logs = Join-Path $t.Root 'logs'
        # A name no IIS pool or application on the machine running this can already have.
        $alias = 'cdt11' + [guid]::NewGuid().ToString('N').Substring(0, 12)
        # Paths and file contents, not timestamps: a directory's write time, read back by enumeration,
        # lagged the file just created in it by one clock tick often enough to fail this test (2 of
        # 10 runs alone). A plan that creates, deletes or changes anything still changes this.
        $snapshot = {
            param($Root)
            @(Get-ChildItem -LiteralPath $Root -Recurse -Force | Sort-Object FullName | ForEach-Object {
                    if ($_.PSIsContainer) {
                        '{0}|dir' -f $_.FullName.Substring($Root.Length)
                    } else {
                        '{0}|{1}|{2}' -f $_.FullName.Substring($Root.Length), $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
                    }
                }) -join "`n"
        }
        try {
            $before = & $snapshot $t.Root
            $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Resolve-Path $script:InstallerPath).Path `
                -PlanOnly -NonInteractive -RegenerateAppSettings -PublishPath $t.Publish -LogRoot $logs `
                -AppAlias $alias -AppPoolName $alias -AdminGroups 'CONTOSO\Exchange Admins' 2>&1
            $exitCode = $LASTEXITCODE
            $text = @($out | ForEach-Object { "$_" }) -join "`n"
            $exitCode | Should -Be 0 -Because $text
            $text | Should -Match ([regex]::Escape("Config DB   : $shared (shared, ConfigStore:Path kept from the existing appsettings.json)"))
            $text | Should -Match ([regex]::Escape("PLAN Write appsettings.json at $($t.AppSettings) with ConfigStore:Path = $shared"))
            $text | Should -Match ('PLAN Back up the config database before upgrading \(via [^\r\n]*\): ' + [regex]::Escape($shared))
            $text | Should -Match 'Plan only\. No changes were made\.'
            & $snapshot $t.Root | Should -BeExactly $before -Because 'a plan creates and changes nothing'
        } finally {
            Remove-Item -LiteralPath $t.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Describe 'cdt-18: the pool restarts only after a complete mirror, confirmed, and a failed restart never hides the real error' {
    # The mirror ran in a try whose finally called Start-WebAppPool unconditionally: a mirror that
    # failed part-way was followed by a restart over a mix of builds, a start that threw replaced the
    # mirror failure, and a start IIS accepted but never completed went unnoticed.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt18Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        # The mirror's own try - the one whose body holds the mirror call directly - and the block
        # around it (since cdt-23 the body of the try that removes staging, not the script's top
        # level), so its flags before it and the restart check after it are read as its siblings.
        $script:Cdt18Mirror = $script:Cdt18Ast.Find({
                param($n)
                $n -is [System.Management.Automation.Language.TryStatementAst] -and
                @($n.Body.Statements | Where-Object { $_.Extent.Text -like 'Invoke-RobocopyChecked -Description "Deploy application files"*' }).Count -gt 0
            }, $true)
        if ($null -eq $script:Cdt18Mirror) { throw 'the installer has no try around the mirror' }
        $script:Cdt18Statements = @($script:Cdt18Mirror.Parent.Statements)
        $script:Cdt18TryAt = [array]::IndexOf($script:Cdt18Statements, $script:Cdt18Mirror)
    }

    It 'gates the confirmed restart on a complete mirror and keeps every failure its own (AST)' {
        $statements = $script:Cdt18Statements
        $script:Cdt18TryAt | Should -BeGreaterThan 1 -Because 'the mirror runs in a try at script level'
        $mirror = $statements[$script:Cdt18TryAt]

        $statements[$script:Cdt18TryAt - 2].Extent.Text | Should -BeExactly '$mirrorSucceeded = $false'
        $statements[$script:Cdt18TryAt - 1].Extent.Text | Should -BeExactly '$poolStartError = $null'

        $body = @($mirror.Body.Statements)
        $body.Count | Should -Be 2
        $body[0].Extent.Text | Should -BeLike 'Invoke-RobocopyChecked -Description "Deploy application files"*'
        $body[1].Extent.Text | Should -BeExactly '$mirrorSucceeded = $true' -Because 'the mirror counts as done only once the checked runner has returned'
        @($script:Cdt18Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Extent.Text -eq '$mirrorSucceeded = $true' }, $true)).Count | Should -Be 1

        $mirror.CatchClauses.Count | Should -Be 1
        $failure = $mirror.CatchClauses[0].Body.Statements[0].Extent.Text
        $failure | Should -BeLike 'Write-Fail "$($_.Exception.Message)*' -Because 'the original failure leads the message'
        foreach ($fact in 'LEFT STOPPED', '$PublishPath', '$stagingPath', 'ConfigBackups') {
            $failure | Should -Match ([regex]::Escape($fact)) -Because "a failed mirror must say what it left and what to do ($fact)"
        }

        $starts = @($mirror.Finally.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Start-AppPoolVerified' }, $true))
        $starts.Count | Should -Be 1 -Because 'the restart is confirmed, not assumed (A38)'
        @($script:Cdt18Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Start-WebAppPool' }, $true)).Count |
            Should -Be 0 -Because 'an unconfirmed start reported a down application as installed'
        $chain = @()
        $node = $starts[0].Parent
        while ($null -ne $node -and -not [object]::ReferenceEquals($node, $mirror)) { $chain += $node; $node = $node.Parent }
        $gate = @($chain | Where-Object { $_ -is [System.Management.Automation.Language.IfStatementAst] })
        $gate.Count | Should -Be 1
        $gate[0].Clauses[0].Item1.Extent.Text | Should -BeExactly '$mirrorSucceeded' -Because 'no restart over a partial publish'
        ($starts[0].Extent.StartOffset -ge $gate[0].Clauses[0].Item2.Extent.StartOffset -and $starts[0].Extent.EndOffset -le $gate[0].Clauses[0].Item2.Extent.EndOffset) | Should -BeTrue
        $plan = @($chain | Where-Object { $_ -is [System.Management.Automation.Language.CommandAst] -and $_.GetCommandName() -eq 'Invoke-PlanOrAction' })
        $plan.Count | Should -Be 1 -Because 'the restart is still a plan step (Invariant 4)'
        $guards = @($chain | Where-Object { $_ -is [System.Management.Automation.Language.TryStatementAst] })
        $guards.Count | Should -Be 1 -Because 'the restart has its own try inside the finally'
        $guards[0].CatchClauses.Count | Should -Be 1
        $catch = $guards[0].CatchClauses[0].Body
        $catch.Extent.Text | Should -Match ([regex]::Escape('$poolStartError = $_.Exception.Message'))
        @($catch.FindAll({ param($n)
                    $n -is [System.Management.Automation.Language.ThrowStatementAst] -or
                    ($n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Write-Fail') }, $true)).Count |
            Should -Be 0 -Because 'a throw from the finally would replace the error that is propagating'

        $checks = @(for ($j = $script:Cdt18TryAt + 1; $j -lt $statements.Count; $j++) {
                if ($statements[$j] -is [System.Management.Automation.Language.IfStatementAst] -and $statements[$j].Clauses[0].Item1.Extent.Text -eq '$poolStartError') { $statements[$j] }
            })
        $checks.Count | Should -Be 1 -Because 'a failed restart is its own failure once the files are deployed'
        $checks[0].Clauses[0].Item2.Statements[0].Extent.Text | Should -BeLike 'Write-Fail "The files are deployed, but app pool*'
        $done = $script:Cdt18Ast.Extent.Text.IndexOf('Write-Ok "Install/update complete."')
        $done | Should -BeGreaterThan $checks[0].Extent.EndOffset -Because 'the check comes before the success banner'
    }

    It 'runs the real region: a failed mirror never starts the pool, and an unconfirmed start fails the run (behavioural)' {
        foreach ($name in 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction') {
            $fn = $script:Cdt18Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        $statements = $script:Cdt18Statements
        $from = $script:Cdt18TryAt
        while ($from -gt 0 -and $statements[$from - 1].Extent.Text -match '^\$(mirrorSucceeded|poolStartError) = ') { $from-- }
        $to = $script:Cdt18TryAt
        for ($j = $script:Cdt18TryAt + 1; $j -lt $statements.Count; $j++) {
            if ($statements[$j].Extent.Text -match '^if \(\$poolStartError\)') { $to = $j; break }
        }
        $region = ($statements[$from..$to] | ForEach-Object { $_.Extent.Text }) -join "`n"

        ${function:Invoke-RobocopyChecked} = { param($Arguments, $Description) $null = $Arguments; $script:cdt18Calls.Add('robocopy'); if ($script:cdt18MirrorFails) { Write-Fail "robocopy failed with exit code 8 during: $Description" } }
        ${function:Start-AppPoolVerified} = { param($Name) $script:cdt18Calls.Add('start'); if ($script:cdt18StartFails) { throw "App pool '$Name' is 'Stopped' after 60 seconds, not Started. The application is DOWN." }; 'Started' }
        ${function:Start-WebAppPool} = { param($Name) $null = $Name; $script:cdt18Calls.Add('unverified-start') }
        function Write-DeploymentManifest { $script:cdt18Calls.Add('manifest') }

        $run = {
            param([bool]$MirrorFails, [bool]$StartFails, [bool]$Plan)
            $script:cdt18Calls = New-Object System.Collections.Generic.List[string]
            $script:cdt18MirrorFails = $MirrorFails
            $script:cdt18StartFails = $StartFails
            $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt18_' + [guid]::NewGuid().ToString('N'))
            # Read only by the lifted region.
            Set-Variable -Name stagingPath -Value (Join-Path $root 'publish.staging.x')
            Set-Variable -Name PublishPath -Value (Join-Path $root 'publish')
            Set-Variable -Name LogRoot -Value (Join-Path $root 'logs')
            Set-Variable -Name repoRoot -Value (Join-Path $root 'source')
            Set-Variable -Name AppPoolName -Value 'ExamplePool'
            Set-Variable -Name PlanOnly -Value $Plan
            New-Item -ItemType Directory -Path (Join-Path $root 'publish.staging.x'), (Join-Path $root 'publish') -Force | Out-Null
            $ErrorActionPreference = 'Stop'
            $thrown = $null
            try {
                . ([scriptblock]::Create($region))
            } catch {
                $thrown = $_.Exception.Message
            } finally {
                Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
            }
            [pscustomobject]@{ Thrown = $thrown; Calls = ($script:cdt18Calls -join ',') }
        }

        foreach ($startFails in $false, $true) {
            $failed = & $run $true $startFails $false 6>$null
            $failed.Calls | Should -BeExactly 'robocopy' -Because 'a failed mirror must not restart the pool over a partial publish'
            $failed.Thrown | Should -BeLike 'robocopy failed with exit code 8 during: Deploy application files.*LEFT STOPPED*' -Because 'the mirror failure is the error, and it says what to do'
        }

        $down = & $run $false $true $false 6>$null
        $down.Calls | Should -BeExactly 'robocopy,start,manifest' -Because 'the deploy is complete, so the manifest is still written'
        $down.Thrown | Should -BeLike "The files are deployed, but app pool ExamplePool did not start (App pool 'ExamplePool' is 'Stopped'*DOWN*"

        $clean = & $run $false $false $false 6>$null
        $clean.Thrown | Should -BeNullOrEmpty
        $clean.Calls | Should -BeExactly 'robocopy,start,manifest'

        $planned = & $run $false $false $true 6>$null
        $planned.Thrown | Should -BeNullOrEmpty
        $planned.Calls | Should -Not -Match 'start' -Because '-PlanOnly prints the restart and runs nothing'
    }
}

Describe 'cdt-31: a failed manifest write never hides a failed restart' {
    # The manifest write between the restart and the "application is DOWN" check was unguarded: when
    # it threw after a failed restart, its exception was the one the caller got.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt31Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        $script:Cdt31Mirror = $script:Cdt31Ast.Find({
                param($n)
                $n -is [System.Management.Automation.Language.TryStatementAst] -and
                @($n.Body.Statements | Where-Object { $_.Extent.Text -like 'Invoke-RobocopyChecked -Description "Deploy application files"*' }).Count -gt 0
            }, $true)
        if ($null -eq $script:Cdt31Mirror) { throw 'the installer has no try around the mirror' }
        $script:Cdt31Statements = @($script:Cdt31Mirror.Parent.Statements)
        $script:Cdt31TryAt = [array]::IndexOf($script:Cdt31Statements, $script:Cdt31Mirror)
    }

    It 'writes the manifest in its own try after the mirror, and fails on the restart before the manifest (AST)' {
        $statements = $script:Cdt31Statements
        $functions = @($script:Cdt31Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true))
        $writes = @($script:Cdt31Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Write-DeploymentManifest' }, $true) | Where-Object {
                $call = $_
                @($functions | Where-Object { $call.Extent.StartOffset -ge $_.Extent.StartOffset -and $call.Extent.EndOffset -le $_.Extent.EndOffset }).Count -eq 0
            })
        $writes.Count | Should -Be 1 -Because 'the installer writes the manifest once'
        $guard = $writes[0].Parent
        while ($null -ne $guard -and -not ($guard -is [System.Management.Automation.Language.TryStatementAst])) { $guard = $guard.Parent }
        $guardAt = [array]::IndexOf($statements, $guard)
        $guardAt | Should -BeGreaterThan $script:Cdt31TryAt -Because 'the manifest write has its own try, beside the mirror''s and after it'
        @($guard.Body.Statements).Count | Should -Be 1 -Because 'it guards the manifest write and nothing else'
        $guard.CatchClauses.Count | Should -Be 1
        $catch = $guard.CatchClauses[0].Body
        $catch.Extent.Text | Should -Match ([regex]::Escape('$manifestError = $_.Exception.Message'))
        @($catch.FindAll({ param($n)
                    $n -is [System.Management.Automation.Language.ThrowStatementAst] -or
                    ($n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Write-Fail') }, $true)).Count |
            Should -Be 0 -Because 'its failure is recorded, so the restart failure can stay the one the caller gets'
        $statements[$guardAt - 1].Extent.Text | Should -BeExactly '$manifestError = $null'

        $down = $statements[$guardAt + 1]
        $down | Should -BeOfType ([System.Management.Automation.Language.IfStatementAst])
        $down.Clauses[0].Item1.Extent.Text | Should -BeExactly '$poolStartError' -Because 'the restart failure is checked first'
        $downFail = $down.Clauses[0].Item2.Statements[0].Extent.Text
        $downFail | Should -BeLike 'Write-Fail "The files are deployed, but app pool*'
        $downFail | Should -Match ([regex]::Escape('$manifestError')) -Because 'it also reports a manifest that was not written'
        $manifest = $statements[$guardAt + 2]
        $manifest | Should -BeOfType ([System.Management.Automation.Language.IfStatementAst])
        $manifest.Clauses[0].Item1.Extent.Text | Should -BeExactly '$manifestError' -Because 'a failed manifest write is still a failure, after the restart''s'
        $manifest.Clauses[0].Item2.Statements[0].Extent.Text | Should -BeLike 'Write-Fail "*'
    }

    It 'runs the real region: both failing gives the DOWN failure naming the manifest, and each alone its own (behavioural)' {
        foreach ($name in 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction') {
            $fn = $script:Cdt31Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        $statements = $script:Cdt31Statements
        $from = $script:Cdt31TryAt
        while ($from -gt 0 -and $statements[$from - 1].Extent.Text -match '^\$(mirrorSucceeded|poolStartError) = ') { $from-- }
        # Through the last check after the mirror, whichever order the checks are in.
        $to = $script:Cdt31TryAt
        for ($j = $script:Cdt31TryAt + 1; $j -lt $statements.Count; $j++) {
            if ($statements[$j].Extent.Text -match '^if \(\$(poolStartError|manifestError)\)') { $to = $j }
        }
        $region = ($statements[$from..$to] | ForEach-Object { $_.Extent.Text }) -join "`n"

        ${function:Invoke-RobocopyChecked} = { param($Arguments, $Description) $null = $Arguments, $Description; $script:cdt31Calls.Add('robocopy') }
        ${function:Start-AppPoolVerified} = { param($Name) $script:cdt31Calls.Add('start'); if ($script:cdt31StartFails) { throw "App pool '$Name' is 'Stopped' after 60 seconds, not Started. The application is DOWN." }; 'Started' }
        ${function:Write-DeploymentManifest} = {
            param($PublishFolder, $RepoRoot)
            $null = $RepoRoot
            $script:cdt31Calls.Add('manifest')
            if ($script:cdt31ManifestFails) { throw "Access to the path '$PublishFolder\deployment-manifest.json' is denied." }
        }

        $run = {
            param([bool]$StartFails, [bool]$ManifestFails)
            $script:cdt31Calls = New-Object System.Collections.Generic.List[string]
            $script:cdt31StartFails = $StartFails
            $script:cdt31ManifestFails = $ManifestFails
            $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt31_' + [guid]::NewGuid().ToString('N'))
            # Read only by the lifted region.
            Set-Variable -Name stagingPath -Value (Join-Path $root 'publish.staging.x')
            Set-Variable -Name PublishPath -Value (Join-Path $root 'publish')
            Set-Variable -Name LogRoot -Value (Join-Path $root 'logs')
            Set-Variable -Name repoRoot -Value (Join-Path $root 'source')
            Set-Variable -Name AppPoolName -Value 'ExamplePool'
            Set-Variable -Name PlanOnly -Value $false
            New-Item -ItemType Directory -Path (Join-Path $root 'publish.staging.x'), (Join-Path $root 'publish') -Force | Out-Null
            $ErrorActionPreference = 'Stop'
            $thrown = $null
            try {
                . ([scriptblock]::Create($region))
            } catch {
                $thrown = $_.Exception.Message
            } finally {
                Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
            }
            [pscustomobject]@{ Thrown = $thrown; Calls = ($script:cdt31Calls -join ',') }
        }

        $both = & $run $true $true 6>$null
        $both.Calls | Should -BeExactly 'robocopy,start,manifest'
        $both.Thrown | Should -BeLike "The files are deployed, but app pool ExamplePool did not start (App pool 'ExamplePool' is 'Stopped'*). The application is DOWN until the pool is started by hand.*" -Because 'a failed restart is the error the caller gets, whatever the manifest did'
        $both.Thrown | Should -BeLike "*The deployment manifest was not written either (Access to the path '*deployment-manifest.json' is denied.)*" -Because 'and the manifest failure is reported with it, not lost'

        $downOnly = & $run $true $false 6>$null
        $downOnly.Thrown | Should -BeLike '*The application is DOWN until the pool is started by hand.'
        $downOnly.Calls | Should -BeExactly 'robocopy,start,manifest' -Because 'the files are deployed, so the manifest is still written'

        $manifestOnly = & $run $false $true 6>$null
        $manifestOnly.Thrown | Should -BeLike "The files are deployed and app pool ExamplePool is running, but the deployment manifest was not written to * (Access to the path '*deployment-manifest.json' is denied.)*" -Because 'a failed manifest write is still a failure'

        $clean = & $run $false $false 6>$null
        $clean.Thrown | Should -BeNullOrEmpty
        $clean.Calls | Should -BeExactly 'robocopy,start,manifest'
    }
}

Describe 'cdt-15: an update refuses to move an existing application to another pool or folder' {
    # "Create or update IIS web application" set an EXISTING application's pool and folder to this
    # run's -AppPoolName and -PublishPath, which default to fixed values when omitted: an update
    # without them moved the live application to a new pool (new identity) and/or a new folder (a
    # fresh, default-config instance).

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt15Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        # Since cdt-48 the folder comparison is the module's Test-SamePhysicalFolder, which the
        # installer imports from tools\AppPoolControl.psm1 before the check runs; imported here too.
        foreach ($name in 'Write-Fail', 'Assert-ApplicationTargetUnchanged') {
            $fn = $script:Cdt15Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        Import-Module (Join-Path $PSScriptRoot '..\..\tools\AppPoolControl.psm1') -Force
    }

    AfterAll {
        Remove-Module AppPoolControl -Force -ErrorAction SilentlyContinue
    }

    It 'passes a fresh install and an in-place update, however IIS spells the folder' {
        { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $false -ExistingPool '' -ExistingPhysicalPath '' -AppPoolName 'Pool' -PublishPath 'D:\apps\App' } | Should -Not -Throw
        foreach ($spelling in 'D:\apps\App', 'd:\APPS\app', 'D:\apps\App\', 'D:/apps/App', 'D:\apps\x\..\App') {
            { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $true -ExistingPool 'pool' -ExistingPhysicalPath $spelling -AppPoolName 'Pool' -PublishPath 'D:\apps\App' } |
                Should -Not -Throw -Because "'$spelling' is the same folder, and pool names compare case-insensitively"
        }
        $env:CDT15_ROOT = 'D:\apps'
        try {
            { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $true -ExistingPool 'Pool' -ExistingPhysicalPath '%CDT15_ROOT%\App' -AppPoolName 'Pool' -PublishPath 'D:\apps\App' } |
                Should -Not -Throw -Because 'IIS often stores the folder with an environment variable'
        } finally {
            Remove-Item Env:\CDT15_ROOT -ErrorAction SilentlyContinue
        }
    }

    It 'refuses <Case>, naming what IIS reports and what to re-run with' -TestCases @(
        @{ Case = 'a different pool'; Pool = 'PortalPool'; Folder = 'D:\apps\App'; Expect = @("app pool 'PortalPool'", "-AppPoolName 'Pool'") }
        @{ Case = 'a different folder'; Pool = 'Pool'; Folder = 'D:\apps\Portal'; Expect = @("files at 'D:\apps\Portal'", "-PublishPath 'D:\apps\App'") }
        @{ Case = 'both'; Pool = 'PortalPool'; Folder = 'D:\apps\Portal'; Expect = @("app pool 'PortalPool'", "files at 'D:\apps\Portal'") }
        @{ Case = 'a folder that only starts with the run''s'; Pool = 'Pool'; Folder = 'D:\apps\AppOther'; Expect = @("files at 'D:\apps\AppOther'") }
        @{ Case = 'an existing application with no folder'; Pool = 'Pool'; Folder = ''; Expect = @("files at ''") }
    ) {
        $err = $null
        try { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $true -ExistingPool $Pool -ExistingPhysicalPath $Folder -AppPoolName 'Pool' -PublishPath 'D:\apps\App' } catch { $err = $_ }
        $err | Should -Not -BeNullOrEmpty -Because "an update must not move the live application ($Case)"
        foreach ($text in $Expect) { "$err" | Should -BeLike "*$text*" }
        "$err" | Should -BeLike "*Re-run with -AppPoolName '$Pool' -PublishPath '$Folder'*"
        "$err" | Should -BeLike '*Nothing was changed*'
    }

    It 'takes a junction for the folder it points at, and still refuses a sibling (cdt-48, real files)' {
        # The comparison was literal: IIS serving the application through a junction to the folder this
        # run names read as a move, and the update was refused, while the installer's own
        # Assert-AppPoolServesPath, later in the run, already took the junction for the folder (cdt-46).
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt48_' + [guid]::NewGuid().ToString('N'))
        $folder = Join-Path $root 'Publish Folder With A Long Name'
        $sibling = Join-Path $root 'Another Publish Folder'
        $link = Join-Path $root 'link'
        try {
            New-Item -ItemType Directory -Path $folder, $sibling -Force | Out-Null
            $null = cmd /c "mklink /J `"$link`" `"$folder`""
            Test-Path -LiteralPath $link | Should -BeTrue -Because 'the junction fixture exists'

            { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $true -ExistingPool 'Pool' -ExistingPhysicalPath $link -AppPoolName 'Pool' -PublishPath $folder } |
                Should -Not -Throw -Because 'IIS at the junction is the folder this run names: an update in place'
            { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $true -ExistingPool 'Pool' -ExistingPhysicalPath $folder -AppPoolName 'Pool' -PublishPath "$link\" } |
                Should -Not -Throw -Because 'and the other way round, whatever the trailing separator'

            $err = $null
            try { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $true -ExistingPool 'Pool' -ExistingPhysicalPath $link -AppPoolName 'Pool' -PublishPath $sibling } catch { $err = $_ }
            $err | Should -Not -BeNullOrEmpty -Because 'a sibling folder is another folder, however IIS spells the one it serves'
            "$err" | Should -BeLike "*files at '$link' (this run: -PublishPath '$sibling')*Nothing was changed*"
        } finally {
            if (Test-Path -LiteralPath $link) { [System.IO.Directory]::Delete($link) }
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'names a spelling it cannot resolve on disk, and only that one (cdt-52, real files)' {
        # The refusal named both folders but not that one of them is missing. Test-SamePhysicalFolder
        # matches two spellings by final path only when both exist, so a missing one reads as a move;
        # the note says which, in deploy.ps1's words (its cdt-46 test pins the same sentence).
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt52_' + [guid]::NewGuid().ToString('N'))
        $folder = Join-Path $root 'Publish Folder'
        $sibling = Join-Path $root 'Another Publish Folder'
        $missing = Join-Path $root 'missing'
        $gone = Join-Path $root 'gone'
        $note = 'A spelling that cannot be resolved on disk is not taken as the same folder:'
        $refusal = {
            param([string]$Pool, [string]$Served, [string]$Publish)
            $thrown = $null
            try { Assert-ApplicationTargetUnchanged -Location 'Site/App' -Exists $true -ExistingPool $Pool -ExistingPhysicalPath $Served -AppPoolName 'Pool' -PublishPath $Publish } catch { $thrown = $_.Exception.Message }
            $thrown
        }
        try {
            New-Item -ItemType Directory -Path $folder, $sibling -Force | Out-Null

            & $refusal 'Pool' $folder $missing |
                Should -BeLike "IIS application Site/App already exists, with files at '$folder' (this run: -PublishPath '$missing'). $note '$missing'. An update must name the pool and folder it was installed with*Re-run with -AppPoolName 'Pool' -PublishPath '$folder'*Nothing was changed." -Because 'the run names a folder that is not there'
            & $refusal 'Pool' $missing $folder |
                Should -BeLike "*(this run: -PublishPath '$folder'). $note '$missing'. An update*" -Because 'IIS names a folder that is not there, and the one that exists is not named'
            & $refusal 'Pool' $missing $gone |
                Should -BeLike "*(this run: -PublishPath '$gone'). $note '$missing', '$gone'. An update*" -Because 'neither is there: both are named, IIS first'

            foreach ($case in @(
                    @{ Pool = 'Pool'; Served = $folder; Publish = $sibling; Because = 'two folders that both exist and differ are refused as before' }
                    @{ Pool = 'OtherPool'; Served = $missing; Publish = $missing; Because = 'only the pool differs: one spelling, so there is no folder to resolve' }
                    @{ Pool = 'Pool'; Served = ''; Publish = $folder; Because = 'an application with no folder is refused, and an empty spelling is not named' }
                )) {
                $thrown = & $refusal $case.Pool $case.Served $case.Publish
                $thrown | Should -BeLike '*Nothing was changed.' -Because $case.Because
                $thrown | Should -Not -BeLike "*$note*" -Because $case.Because
            }
        } finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'reads the application and asserts once, at script level, before anything changes (AST)' {
        $ast = $script:Cdt15Ast
        $statements = @($ast.EndBlock.Statements)
        $find = { param($test) for ($i = 0; $i -lt $statements.Count; $i++) { if (& $test $statements[$i]) { $i } } }

        $reads = @(& $find { param($st) $st -is [System.Management.Automation.Language.TryStatementAst] -and $st.Body.Extent.Text -match ([regex]::Escape('$existingApplication = Get-WebApplication -Name $AppAlias -Site $ParentSite -ErrorAction Stop')) })
        $reads.Count | Should -Be 1 -Because 'the application is read once, at script level'
        $asserts = @(& $find { param($st) $st.Extent.Text -like 'Assert-ApplicationTargetUnchanged *' })
        $asserts.Count | Should -Be 1
        $assert = $statements[$asserts[0]].PipelineElements[0]
        foreach ($pair in @(@('Location', '"$ParentSite/$AppAlias"'), @('Exists', '($null -ne $existingApplication)'), @('ExistingPool', '"$($existingApplication.applicationPool)"'), @('ExistingPhysicalPath', '"$($existingApplication.PhysicalPath)"'), @('AppPoolName', '$AppPoolName'), @('PublishPath', '$PublishPath'))) {
            $element = @($assert.CommandElements)
            $value = $null
            for ($k = 1; $k -lt $element.Count; $k++) {
                if ($element[$k] -is [System.Management.Automation.Language.CommandParameterAst] -and $element[$k].ParameterName -eq $pair[0]) { $value = $element[$k + 1].Extent.Text }
            }
            $value | Should -BeExactly $pair[1] -Because "-$($pair[0]) carries what IIS reported or what this run would set"
        }
        $refusal = @(& $find { param($st) $st -is [System.Management.Automation.Language.IfStatementAst] -and $st.Clauses[0].Item1.Extent.Text -eq '$applicationLookupFailed' })
        $refusal.Count | Should -Be 1
        $statements[$refusal[0]].Extent.Text | Should -Match '(?s)if \(\$PlanOnly\) \{\s*Write-Warn.*\} else \{\s*Write-Fail' -Because 'an unreadable application warns a plan and refuses a real run'

        $import = @(& $find { param($st) $st -is [System.Management.Automation.Language.IfStatementAst] -and $st.Extent.Text -match 'Import-Module WebAdministration' })
        $import.Count | Should -Be 1
        $import[0] | Should -BeLessThan $reads[0] -Because 'the module and the site come first'
        $reads[0] | Should -BeLessThan $refusal[0]
        $refusal[0] | Should -BeLessThan $asserts[0]
        $identity = @(& $find { param($st) $st.Extent.Text -like '$identityPlan = Resolve-AppPoolIdentityPlan*' })
        $asserts[0] | Should -BeLessThan $identity[0] -Because 'nothing about the pool is decided before the target is known to be the existing one'
        $firstChange = @(& $find { param($st) $st.Extent.Text -like 'Invoke-PlanOrAction *' -or $st.Extent.Text -like 'Set-DirectoryAcl *' })[0]
        $asserts[0] | Should -BeLessThan $firstChange -Because 'it refuses before anything is changed'
    }
}

Describe 'cdt-21: a ConfigStore:Path naming a missing database is refused before anything changes' {
    # A kept key naming a missing file was caught only inside the backup step - after the host had
    # been reconfigured, never in a plan, and not at all with -SkipConfigBackup.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt21Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        foreach ($name in 'Write-Fail', 'Assert-ConfigStorePlanDatabase') {
            $fn = $script:Cdt21Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }
    }

    It 'refuses a key naming a missing file, says where it came from, and passes an existing file or no key' {
        $dir = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt21_' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        try {
            $missing = Join-Path $dir 'missing.db'
            $present = Join-Path $dir 'present.db'
            Set-Content -LiteralPath $present -Value 'x' -Encoding ascii
            $err = $null
            try { Assert-ConfigStorePlanDatabase -Plan ([pscustomobject]@{ Path = $missing; Source = 'Existing' }) -AppSettingsPath 'X:\p\appsettings.json' } catch { $err = $_ }
            $err | Should -Not -BeNullOrEmpty -Because 'the app will not start on a configured database that is not there'
            foreach ($text in 'from the existing X:\p\appsettings.json', "names '$missing' but no database exists there", 'Nothing was changed') { "$err" | Should -BeLike "*$text*" }
            { Assert-ConfigStorePlanDatabase -Plan ([pscustomobject]@{ Path = $missing; Source = 'Supplied' }) -AppSettingsPath 'X:\p\appsettings.json' } | Should -Throw -ExpectedMessage '*from -ConfigStorePath*'
            { Assert-ConfigStorePlanDatabase -Plan ([pscustomobject]@{ Path = $present; Source = 'Existing' }) -AppSettingsPath 'X:\p\appsettings.json' } | Should -Not -Throw
            { Assert-ConfigStorePlanDatabase -Plan ([pscustomobject]@{ Path = $null; Source = 'None' }) -AppSettingsPath 'X:\p\appsettings.json' } | Should -Not -Throw -Because 'the per-instance default is created on first start'
        } finally {
            Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'is checked right after the decision, before the banner and every change, whatever -SkipConfigBackup says (AST)' {
        $statements = @($script:Cdt21Ast.EndBlock.Statements)
        $decisionAt = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like '$configStorePlan = Resolve-ConfigStorePlan *') { $i } })
        $decisionAt.Count | Should -Be 1
        $statements[$decisionAt[0] + 1].Extent.Text | Should -BeExactly 'Assert-ConfigStorePlanDatabase -Plan $configStorePlan -AppSettingsPath $configPath' -Because 'the decided key is checked before anything uses it'
        @($script:Cdt21Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Assert-ConfigStorePlanDatabase' }, $true)).Count | Should -Be 1
        $banner = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like 'Write-Host "  Config DB*') { $i } })
        $firstChange = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like 'Invoke-PlanOrAction *' -or $statements[$i].Extent.Text -like 'Set-DirectoryAcl *') { $i } })[0]
        ($decisionAt[0] + 1) | Should -BeLessThan $banner[0]
        ($decisionAt[0] + 1) | Should -BeLessThan $firstChange
    }

    It 'a -PlanOnly run with -SkipConfigBackup now refuses an instance whose key names a missing file, and creates nothing (Windows PowerShell 5.1)' {
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt21_' + [guid]::NewGuid().ToString('N'))
        $publish = Join-Path $root 'publish'
        New-Item -ItemType Directory -Path (Join-Path $publish 'config') -Force | Out-Null
        $missing = Join-Path $root 'shared\exchangeadmin.db'
        Set-Content -LiteralPath (Join-Path $publish 'appsettings.json') -Encoding UTF8 -Value (@{ AllowedHosts = '*'; ConfigStore = @{ Path = $missing } } | ConvertTo-Json -Depth 5)
        $alias = 'cdt21' + [guid]::NewGuid().ToString('N').Substring(0, 12)
        $snapshot = {
            param($Root)
            @(Get-ChildItem -LiteralPath $Root -Recurse -Force | Sort-Object FullName | ForEach-Object {
                    if ($_.PSIsContainer) { '{0}|dir' -f $_.FullName.Substring($Root.Length) }
                    else { '{0}|{1}|{2}' -f $_.FullName.Substring($Root.Length), $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
                }) -join "`n"
        }
        try {
            $before = & $snapshot $root
            $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Resolve-Path $script:InstallerPath).Path `
                -PlanOnly -NonInteractive -SkipConfigBackup -PublishPath $publish -LogRoot (Join-Path $root 'logs') `
                -AppAlias $alias -AppPoolName $alias -AdminGroups 'CONTOSO\Exchange Admins' 2>&1
            $exitCode = $LASTEXITCODE
            $text = @($out | ForEach-Object { "$_" }) -join "`n"
            $exitCode | Should -Not -Be 0 -Because 'a plan must not complete over an instance that cannot start'
            # Windows PowerShell wraps an error at the console width, anywhere in the text; wrapping
            # only ever inserts whitespace, so compare with all of it removed.
            $expected = "names '$missing' but no database exists there" -replace '\s+', ''
            ($text -replace '\s+', '') | Should -Match ([regex]::Escape($expected))
            $text | Should -Not -Match 'Plan only\. No changes were made\.'
            & $snapshot $root | Should -BeExactly $before -Because 'the refusal comes before anything is written'
        } finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Describe 'cdt-57: an application IIS already serves is not deployed over while its folder has no appsettings.json' {
    # The cdt-21 check refuses a CONFIGURED key whose database is missing; a MISSING appsettings.json
    # was simply "no key", so the run generated one naming none and the instance opened a fresh
    # per-instance database, leaving the shared one it had been running on behind and unbacked-up.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt57Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        foreach ($name in 'Write-Fail', 'Assert-ExistingApplicationConfigKnown') {
            $fn = $script:Cdt57Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }
    }

    It 'refuses only an existing application whose folder has lost the file, and takes -ConfigStorePath as the answer (real files)' {
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt57_' + [guid]::NewGuid().ToString('N'))
        $gone = Join-Path $root 'Publish Folder'
        $kept = Join-Path $root 'Another Publish Folder'
        $shared = Join-Path $root 'shared\exchangeadmin.db'
        $refusal = {
            param([bool]$Exists, [string]$Folder, [string]$Supplied)
            $thrown = $null
            try { Assert-ExistingApplicationConfigKnown -Location 'Site/App' -Exists $Exists -PublishPath $Folder -SuppliedConfigStorePath $Supplied } catch { $thrown = $_.Exception.Message }
            $thrown
        }
        try {
            New-Item -ItemType Directory -Path (Join-Path $gone 'config'), $kept -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $kept 'appsettings.json') -Value '{ "AllowedHosts": "*" }' -Encoding UTF8
            # The folder it lost the file from still holds a per-instance database: that must not excuse
            # the run, because nothing says the process was opening THAT one.
            Set-Content -LiteralPath (Join-Path $gone 'config\exchangeadmin.db') -Value 'db' -Encoding UTF8

            & $refusal $true $gone '' |
                Should -BeLike "IIS application Site/App already exists, but there is no appsettings.json at '$gone\appsettings.json'. Its running process may have been started with a ConfigStore:Path naming a shared config database*would open a new database of its own under '$gone\config' and leave the one it was using behind, with no verified backup of that one taken. Re-run with -ConfigStorePath naming the database this instance opens, restore its appsettings.json, or remove the application from IIS first if it has no configuration to keep. Nothing was changed." -Because 'nothing on disk says which database the running process opened'

            & $refusal $true $gone '   ' |
                Should -BeLike '*no appsettings.json*Nothing was changed.' -Because 'whitespace is not a supplied path'

            foreach ($case in @(
                    @{ Case = 'the operator names the database the instance opens'; Exists = $true; Folder = $gone; Supplied = $shared }
                    @{ Case = 'the folder has its appsettings.json'; Exists = $true; Folder = $kept; Supplied = '' }
                    @{ Case = 'the folder has its appsettings.json and a path is supplied too'; Exists = $true; Folder = $kept; Supplied = $shared }
                    @{ Case = 'a fresh install: IIS serves no application here'; Exists = $false; Folder = $gone; Supplied = '' }
                )) {
                & $refusal $case.Exists $case.Folder $case.Supplied |
                    Should -BeNullOrEmpty -Because "this run is not refused here ($($case.Case))"
            }
        } finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'is asked once, right after the move check, before anything is written (AST)' {
        $statements = @($script:Cdt57Ast.EndBlock.Statements)
        $moveCheck = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like 'Assert-ApplicationTargetUnchanged *') { $i } })
        $moveCheck.Count | Should -Be 1
        $call = $statements[$moveCheck[0] + 1]
        $call.Extent.Text | Should -BeExactly 'Assert-ExistingApplicationConfigKnown -Location "$ParentSite/$AppAlias" -Exists ($null -ne $existingApplication) -PublishPath $PublishPath -SuppliedConfigStorePath $ConfigStorePath' -Because 'the folder is known to be the one IIS serves only once the move check has passed'
        @($script:Cdt57Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Assert-ExistingApplicationConfigKnown' }, $true)).Count |
            Should -Be 1 -Because 'it is asked once, at script level, on every run'
        $firstChange = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like 'Invoke-PlanOrAction *' -or $statements[$i].Extent.Text -like 'Set-DirectoryAcl *') { $i } })[0]
        ($moveCheck[0] + 1) | Should -BeLessThan $firstChange -Because 'a refused run must leave the host untouched'
    }

    It 'raises no false refusal on a -PlanOnly run with no appsettings.json and no application to read (Windows PowerShell 5.1)' {
        # A plan on a host without the IIS provider cannot read the application, so $existingApplication
        # is $null and this check must not fire - the cdt-15 warning already says the plan could not
        # check. The run must still complete, and write nothing.
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt57_' + [guid]::NewGuid().ToString('N'))
        $publish = Join-Path $root 'publish'
        New-Item -ItemType Directory -Path (Join-Path $publish 'config') -Force | Out-Null
        $alias = 'cdt57' + [guid]::NewGuid().ToString('N').Substring(0, 12)
        $snapshot = {
            param($Root)
            @(Get-ChildItem -LiteralPath $Root -Recurse -Force | Sort-Object FullName | ForEach-Object {
                    if ($_.PSIsContainer) { '{0}|dir' -f $_.FullName.Substring($Root.Length) }
                    else { '{0}|{1}|{2}' -f $_.FullName.Substring($Root.Length), $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
                }) -join "`n"
        }
        try {
            $before = & $snapshot $root
            $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Resolve-Path $script:InstallerPath).Path `
                -PlanOnly -NonInteractive -SkipConfigBackup -PublishPath $publish -LogRoot (Join-Path $root 'logs') `
                -AppAlias $alias -AppPoolName $alias -AdminGroups 'CONTOSO\Exchange Admins' 2>&1
            $exitCode = $LASTEXITCODE
            $text = @($out | ForEach-Object { "$_" }) -join "`n"
            $exitCode | Should -Be 0 -Because "the plan must complete; it said: $text"
            $text | Should -Match 'Plan only\. No changes were made\.'
            ($text -replace '\s+', '') | Should -Not -Match 'thereisnoappsettings\.jsonat' -Because 'no application was read, so there is nothing to refuse'
            & $snapshot $root | Should -BeExactly $before -Because 'a plan writes nothing'
        } finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
Describe 'cdt-22: the shared database folder is granted from the decided key, not only when -ConfigStorePath is re-stated' {
    # The grant on the shared database's folder (SQLite writes -wal/-shm beside it) followed the
    # parameter, so an update that kept the key and changed the pool identity left the new identity
    # unable to open the database the app uses.

    It 'takes the folder from the decision, after it, and nowhere else (AST)' {
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        $statements = @($ast.EndBlock.Statements)
        $checkAt = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like 'Assert-ConfigStorePlanDatabase *') { $i } })
        $checkAt.Count | Should -Be 1
        $statements[$checkAt[0] + 1].Extent.Text | Should -BeExactly '$sharedConfigDir = $null'
        $derive = $statements[$checkAt[0] + 2]
        $derive | Should -BeOfType ([System.Management.Automation.Language.IfStatementAst])
        $derive.Clauses[0].Item1.Extent.Text | Should -BeExactly '$configStorePlan.Path' -Because 'the database the instance opens, kept or supplied'
        $derive.Clauses[0].Item2.Statements[0].Extent.Text | Should -BeExactly '$sharedConfigDir = Split-Path -Parent $configStorePlan.Path'
        $assignments = @($ast.FindAll({ param($n)
                    $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                    $n.Left -is [System.Management.Automation.Language.VariableExpressionAst] -and
                    $n.Left.VariablePath.UserPath -eq 'sharedConfigDir' }, $true))
        $assignments.Count | Should -Be 2 -Because 'reset, then derived from the decision - nowhere else'
    }

    It 'a -PlanOnly run that keeps a shared key and changes the identity grants the new identity the shared folder (Windows PowerShell 5.1)' {
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt22_' + [guid]::NewGuid().ToString('N'))
        $publish = Join-Path $root 'publish'
        $sharedDir = Join-Path $root 'shared'
        New-Item -ItemType Directory -Path (Join-Path $publish 'config'), $sharedDir -Force | Out-Null
        $shared = Join-Path $sharedDir 'exchangeadmin.db'
        Set-Content -LiteralPath $shared -Value 'placeholder' -Encoding ascii
        Set-Content -LiteralPath (Join-Path $publish 'appsettings.json') -Encoding UTF8 -Value (@{ AllowedHosts = '*'; ConfigStore = @{ Path = $shared } } | ConvertTo-Json -Depth 5)
        $alias = 'cdt22' + [guid]::NewGuid().ToString('N').Substring(0, 12)
        try {
            $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Resolve-Path $script:InstallerPath).Path `
                -PlanOnly -NonInteractive -PublishPath $publish -LogRoot (Join-Path $root 'logs') `
                -AppAlias $alias -AppPoolName $alias -ServiceAccount 'CONTOSO\svc-new' -AdminGroups 'CONTOSO\Exchange Admins' 2>&1
            $exitCode = $LASTEXITCODE
            $text = @($out | ForEach-Object { "$_" }) -join "`n"
            $exitCode | Should -Be 0 -Because $text
            $expected = "PLAN Grant CONTOSO\svc-new (OI)(CI)M on $sharedDir" -replace '\s+', ''
            ($text -replace '\s+', '') | Should -Match ([regex]::Escape($expected)) -Because 'the new identity must be able to open the database the app uses, without -ConfigStorePath being repeated'
        } finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Describe 'cdt-23: a failed run removes its staging publish' {
    # The staging publish was removed only after a successful mirror, so every failure after the
    # publish left a full copy of the build - and any appsettings.json the source tree carries -
    # next to the publish folder.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt23Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        $script:Cdt23Outer = @($script:Cdt23Ast.FindAll({
                    param($n)
                    $n -is [System.Management.Automation.Language.TryStatementAst] -and $null -ne $n.Finally -and
                    $n.Finally.Extent.Text -match 'Remove-Item -LiteralPath \$stagingPath'
                }, $true))
    }

    It 'covers every command from the publish to the restart check with a finally that removes staging (AST)' {
        $script:Cdt23Outer.Count | Should -Be 1 -Because 'one try owns the staging folder'
        $outer = $script:Cdt23Outer[0]
        $outer.Finally.Statements.Count | Should -Be 1
        $guard = $outer.Finally.Statements[0]
        $guard | Should -BeOfType ([System.Management.Automation.Language.IfStatementAst])
        $guard.Clauses[0].Item1.Extent.Text | Should -BeExactly '-not $PlanOnly' -Because 'a plan creates no staging'
        $guard.Clauses[0].Item2.Statements[0].Extent.Text | Should -BeExactly 'Remove-Item -LiteralPath $stagingPath -Recurse -Force -ErrorAction SilentlyContinue'
        @($script:Cdt23Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Remove-Item' -and $n.Extent.Text -match '\$stagingPath' }, $true)).Count |
            Should -Be 1 -Because 'the finally is the only place staging is removed'

        $commands = @($script:Cdt23Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true))
        $publish = @($commands | Where-Object { $_.GetCommandName() -eq 'Invoke-PlanOrAction' -and $_.Extent.Text -like '*"dotnet publish to staging*' })
        $publish.Count | Should -Be 1
        $check = $script:Cdt23Ast.Find({ param($n) $n -is [System.Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -eq '$poolStartError' }, $true)
        $check | Should -Not -BeNullOrEmpty
        $region = @($commands | Where-Object {
                $_.Extent.StartOffset -ge $publish[0].Extent.StartOffset -and $_.Extent.EndOffset -le $check.Extent.EndOffset
            })
        $uncovered = foreach ($command in $region) {
            if (-not ($command.Extent.StartOffset -ge $outer.Body.Extent.StartOffset -and $command.Extent.EndOffset -le $outer.Body.Extent.EndOffset)) {
                "line $($command.Extent.StartLineNumber): $($command.GetCommandName())"
            }
        }
        @($uncovered) | Should -BeNullOrEmpty -Because 'a failure there would leave the staging publish behind'
        $names = @($region | ForEach-Object { $_.GetCommandName() })
        foreach ($name in 'Resolve-ConfigDbTool', 'Backup-SqliteConfigDb', 'Stop-AppPoolVerified', 'Invoke-RobocopyChecked', 'Start-AppPoolVerified', 'Write-DeploymentManifest') {
            $names | Should -Contain $name -Because 'the covered region reaches from the publish to the restart'
        }
    }

    It 'runs the real region: a failed publish, a missing db tool, a pool that will not stop and a failed mirror each leave no staging, and keep their own error' {
        foreach ($name in 'Write-Step', 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction') {
            $fn = $script:Cdt23Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        # Found by the publish it holds, not by its finally, so a finally that no longer removes
        # staging still runs here - and fails on the staging assertion, not on a missing region.
        $outer = $script:Cdt23Ast.Find({
                param($n)
                $n -is [System.Management.Automation.Language.TryStatementAst] -and
                @($n.Body.Statements | Where-Object { $_.Extent.Text -like 'Invoke-PlanOrAction "dotnet publish to staging*' }).Count -gt 0
            }, $true)
        $outer | Should -Not -BeNullOrEmpty -Because 'the publish sits in a try, so its finally can remove staging'
        $region = $outer.Extent.Text
        ${function:dotnet} = {
            New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $stagingPath 'appsettings.json') -Value '{ "Secret": "from the checkout" }' -Encoding ascii
            if ($script:cdt23Case -eq 'PublishFails') { $global:LASTEXITCODE = 1 } else { $global:LASTEXITCODE = 0 }
        }
        ${function:Resolve-ConfigDbTool} = { param($AppPath, [switch]$PlanOnly) $null = $AppPath; if (-not $PlanOnly -and $script:cdt23Case -eq 'ToolMissing') { throw 'The config DB tool is missing: ExchangeAdminWeb.dll not found.' }; @{ Summary = 'tool' } }
        ${function:Test-IsSqliteConfigDbPresent} = { param($DbPath) $null = $DbPath; $false }
        # Since cdt-58 the region names the pool's other applications before the folder check, and since
        # cdt-59 the same step reads their active bulk jobs and this instance's; that step has its own
        # tests (the cdt-58 and cdt-59 Describes), so here it says and records nothing.
        ${function:Write-AppPoolSharingReport} = { param($Name, $PublishPath, $AppPath) $null = $Name, $PublishPath, $AppPath }
        ${function:Assert-NoActiveBulkJobsBeforeRecycle} = { param($ConfigDir, $AppPath) $null = $ConfigDir, $AppPath; 0 }
        # Since cdt-32 the region asks IIS what serves the folder before the stop; that check has its
        # own tests (the cdt-32 Describe), so here it passes and records nothing.
        ${function:Assert-AppPoolServesPath} = { param($Name, $PhysicalPath, $NestedNodes) $null = $Name, $PhysicalPath, $NestedNodes }
        ${function:Stop-AppPoolVerified} = { param($Name) $null = $Name; if ($script:cdt23Case -eq 'StopFails') { throw "App pool is still 'Started' after 60 seconds." }; 'Stopped' }
        ${function:Invoke-RobocopyChecked} = { param($Arguments, $Description) $null = $Arguments; if ($script:cdt23Case -eq 'MirrorFails') { Write-Fail "robocopy failed with exit code 8 during: $Description" } }
        ${function:Start-AppPoolVerified} = { param($Name) $null = $Name; 'Started' }
        ${function:Write-DeploymentManifest} = { }

        $run = {
            param([string]$Case)
            $script:cdt23Case = $Case
            $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt23_' + [guid]::NewGuid().ToString('N'))
            $publish = Join-Path $root 'publish'
            New-Item -ItemType Directory -Path $publish -Force | Out-Null
            # Read only by the lifted region.
            Set-Variable -Name PublishPath -Value $publish
            Set-Variable -Name configDir -Value (Join-Path $publish 'config')
            Set-Variable -Name stagingPath -Value "$publish.staging.x"
            Set-Variable -Name LogRoot -Value (Join-Path $root 'logs')
            Set-Variable -Name repoRoot -Value $root
            Set-Variable -Name AppPoolName -Value 'ExamplePool'
            Set-Variable -Name PlanOnly -Value $false
            Set-Variable -Name SkipConfigBackup -Value $false
            Set-Variable -Name configStorePlan -Value ([pscustomobject]@{ Path = $null; DbPath = (Join-Path $publish 'config\exchangeadmin.db'); Source = 'None' })
            $ErrorActionPreference = 'Stop'
            $thrown = $null
            try { . ([scriptblock]::Create($region)) } catch { $thrown = $_.Exception.Message }
            $left = Test-Path -LiteralPath "$publish.staging.x"
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
            [pscustomobject]@{ Thrown = $thrown; StagingLeft = $left }
        }

        $expect = [ordered]@{
            PublishFails = 'dotnet publish failed with exit code 1*'
            ToolMissing  = 'The config DB tool is missing*'
            StopFails    = "App pool is still 'Started'*"
            MirrorFails  = 'robocopy failed with exit code 8 during: Deploy application files.*staging publish*is removed when the installer exits*'
        }
        foreach ($case in $expect.Keys) {
            $result = & $run $case 6>$null
            $result.StagingLeft | Should -BeFalse -Because "a run that fails ($case) must not leave its staging publish behind"
            $result.Thrown | Should -BeLike $expect[$case] -Because 'the failure is still the one the caller sees'
        }
        $clean = & $run 'Success' 6>$null
        $clean.Thrown | Should -BeNullOrEmpty
        $clean.StagingLeft | Should -BeFalse
    }
}

Describe 'cdt-32: the installer asks IIS what serves the folder before it stops the pool and mirrors' {
    # The stop confirmed that -AppPoolName stopped; nothing asked whether another site or application
    # with its files in the publish folder, under a different pool, would keep serving them.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt32Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
    }

    It 'checks the folder in a step of its own right before the stop, and nothing catches its refusal (AST)' {
        $stop = $script:Cdt32Ast.Find({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.Extent.Text -like 'Invoke-PlanOrAction "Stop app pool $AppPoolName and confirm it stopped"*' }, $true)
        $stop | Should -Not -BeNullOrEmpty
        $stopStatement = $stop.Parent
        $statements = @($stopStatement.Parent.Statements)
        $stopAt = [array]::IndexOf($statements, $stopStatement)
        $stopAt | Should -BeGreaterThan 0
        $previous = $statements[$stopAt - 1]
        $previous.Extent.Text | Should -BeLike 'Invoke-PlanOrAction "Confirm that IIS serves *' -Because 'the statement right before the stop step is the folder check'
        $check = $previous.PipelineElements[0]
        $check.GetCommandName() | Should -BeExactly 'Invoke-PlanOrAction' -Because 'the check is a step, so a plan prints it and runs nothing (Invariant 4)'
        $check.CommandElements[1].Extent.Text | Should -BeExactly '"Confirm that IIS serves $PublishPath from app pool $AppPoolName and no other, with nothing else rooted inside it (the mirror replaces the whole folder)"'
        $body = @($check.CommandElements[2].ScriptBlock.EndBlock.Statements)
        $body.Count | Should -Be 1 -Because 'the step is the check and nothing else'
        $body[0].Extent.Text | Should -BeExactly '$null = Assert-AppPoolServesPath -Name $AppPoolName -PhysicalPath $PublishPath -NestedNodes Refuse'
        $calls = @($script:Cdt32Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Assert-AppPoolServesPath' }, $true))
        $calls.Count | Should -Be 1
        $ancestor = $calls[0].Parent
        while ($null -ne $ancestor) {
            if ($ancestor -is [System.Management.Automation.Language.TryStatementAst]) {
                $ancestor.CatchClauses.Count | Should -Be 0 -Because 'a catch around it could swallow the refusal and let the stop and the mirror run'
            }
            $ancestor = $ancestor.Parent
        }
    }

    It 'runs the real region: a folder another pool also serves is refused before anything is stopped or mirrored (behavioural)' {
        foreach ($name in 'Write-Step', 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction') {
            $fn = $script:Cdt32Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        $outer = $script:Cdt32Ast.Find({
                param($n)
                $n -is [System.Management.Automation.Language.TryStatementAst] -and
                @($n.Body.Statements | Where-Object { $_.Extent.Text -like 'Invoke-PlanOrAction "dotnet publish to staging*' }).Count -gt 0
            }, $true)
        $outer | Should -Not -BeNullOrEmpty
        $region = $outer.Extent.Text
        ${function:dotnet} = { New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null; $global:LASTEXITCODE = 0 }
        ${function:Resolve-ConfigDbTool} = { param($AppPath, [switch]$PlanOnly) $null = $AppPath, $PlanOnly; @{ Summary = 'tool' } }
        ${function:Test-IsSqliteConfigDbPresent} = { param($DbPath) $null = $DbPath; $false }
        # cdt-58: the report of the pool's other applications, recorded so its place in the region is
        # pinned here by running it; what it says has its own tests (the cdt-58 and cdt-59 Describes).
        # cdt-59: this instance's own active bulk jobs, read in the same step, recorded the same way. The
        # run's random root is recorded as <root>.
        ${function:Write-AppPoolSharingReport} = { param($Name, $PublishPath, $AppPath) $null = $PublishPath; $script:cdt32Calls.Add("report($Name|$AppPath)".Replace($script:cdt32Root, '<root>')) }
        ${function:Assert-NoActiveBulkJobsBeforeRecycle} = { param($ConfigDir, $AppPath) $script:cdt32Calls.Add("jobs($ConfigDir|$AppPath)".Replace($script:cdt32Root, '<root>')); 0 }
        ${function:Assert-AppPoolServesPath} = {
            param($Name, $PhysicalPath, $NestedNodes)
            $script:cdt32Calls.Add("serves($NestedNodes)")
            if ($script:cdt32ServedElsewhere) { throw "The files at '$PhysicalPath' are served by an app pool other than '$Name': Other Site/Copy runs under 'OtherPool'. Stopping '$Name' would leave that application running while its files are replaced. Name the pool that serves them, or fix the binding." }
            [pscustomobject]@{ Location = 'Example Site/ExampleApp'; ApplicationPool = $Name; PhysicalPath = $PhysicalPath }
        }
        ${function:Stop-AppPoolVerified} = { param($Name) $null = $Name; $script:cdt32Calls.Add('stop'); 'Stopped' }
        ${function:Invoke-RobocopyChecked} = { param($Arguments, $Description) $null = $Arguments, $Description; $script:cdt32Calls.Add('mirror') }
        ${function:Start-AppPoolVerified} = { param($Name) $null = $Name; $script:cdt32Calls.Add('start'); 'Started' }
        ${function:Write-DeploymentManifest} = { $script:cdt32Calls.Add('manifest') }

        $run = {
            param([bool]$ServedElsewhere, [bool]$Plan)
            $script:cdt32Calls = New-Object System.Collections.Generic.List[string]
            $script:cdt32ServedElsewhere = $ServedElsewhere
            $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt32_' + [guid]::NewGuid().ToString('N'))
            $script:cdt32Root = $root
            $publish = Join-Path $root 'publish'
            New-Item -ItemType Directory -Path $publish -Force | Out-Null
            # Read only by the lifted region.
            Set-Variable -Name PublishPath -Value $publish
            Set-Variable -Name configDir -Value (Join-Path $publish 'config')
            Set-Variable -Name stagingPath -Value "$publish.staging.x"
            Set-Variable -Name LogRoot -Value (Join-Path $root 'logs')
            Set-Variable -Name repoRoot -Value $root
            Set-Variable -Name AppPoolName -Value 'ExamplePool'
            Set-Variable -Name PlanOnly -Value $Plan
            Set-Variable -Name SkipConfigBackup -Value $false
            Set-Variable -Name configStorePlan -Value ([pscustomobject]@{ Path = $null; DbPath = (Join-Path $publish 'config\exchangeadmin.db'); Source = 'None' })
            $ErrorActionPreference = 'Stop'
            $said = @(& {
                    try { . ([scriptblock]::Create($region)) } catch { $script:cdt32Thrown = $_.Exception.Message }
                } 6>&1 | ForEach-Object { "$_" })
            $thrown = $script:cdt32Thrown
            $script:cdt32Thrown = $null
            $left = Test-Path -LiteralPath "$publish.staging.x"
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
            [pscustomobject]@{ Thrown = $thrown; Calls = ($script:cdt32Calls -join ','); StagingLeft = $left; Said = ($said -join "`n") }
        }

        $script:cdt32Thrown = $null
        $elsewhere = & $run $true $false
        $elsewhere.Calls | Should -BeExactly 'report(ExamplePool|<root>\publish.staging.x),jobs(<root>\publish\config|<root>\publish.staging.x),serves(Refuse)' -Because 'a folder another pool also serves must stop the run before the pool is stopped or anything mirrored; the report (cdt-58) and this instance''s jobs (cdt-59) come first, read with the staged build, and refuse nothing'
        $elsewhere.Thrown | Should -BeLike "*served by an app pool other than 'ExamplePool'*" -Because 'the refusal is the module''s own'
        $elsewhere.StagingLeft | Should -BeFalse -Because 'the refusal happens inside the try that removes staging'

        $alone = & $run $false $false
        $alone.Thrown | Should -BeNullOrEmpty
        $alone.Calls | Should -BeExactly 'report(ExamplePool|<root>\publish.staging.x),jobs(<root>\publish\config|<root>\publish.staging.x),serves(Refuse),stop,mirror,start,manifest' -Because 'the report names what else stops and this instance''s jobs are read, then the check comes right before the stop'

        $planned = & $run $true $true
        $planned.Thrown | Should -BeNullOrEmpty
        $planned.Calls | Should -Not -Match 'serves|report|jobs' -Because 'a plan prints the report step and the check and runs neither: it reads no jobs (cdt-59)'
        $planned.Said | Should -Match ([regex]::Escape('PLAN Confirm that IIS serves ')) -Because 'the plan shows the check'
        $planned.Said.IndexOf('PLAN Name the IIS applications app pool ExamplePool serves besides ') | Should -BeGreaterOrEqual 0 -Because 'the plan shows the report (cdt-58)'
        $planned.Said.IndexOf('PLAN Name the IIS applications app pool ExamplePool serves besides ') | Should -BeLessThan $planned.Said.IndexOf('PLAN Confirm that IIS serves ')
    }
}

Describe 'cdt-33: only a confirmed stop reaches the installer''s mirror' {
    # The stop accepted 'Absent' with a warning and mirrored, although the run's own pool step
    # creates the pool well before it: an absent pool there is IIS not answering, not a fresh install.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt33Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
    }

    It 'refuses anything but Stopped right after the verified stop, and nothing compares the state with Absent (AST)' {
        $stop = $script:Cdt33Ast.Find({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.Extent.Text -like 'Invoke-PlanOrAction "Stop app pool $AppPoolName and confirm it stopped"*' }, $true)
        $stop | Should -Not -BeNullOrEmpty
        $body = @($stop.CommandElements[2].ScriptBlock.EndBlock.Statements)
        $stopAt = -1
        for ($i = 0; $i -lt $body.Count; $i++) { if ($body[$i].Extent.Text -eq '$poolState = Stop-AppPoolVerified -Name $AppPoolName') { $stopAt = $i } }
        $stopAt | Should -BeGreaterOrEqual 0 -Because 'the step stops the pool through the verified stop'
        $confirmed = $body[$stopAt + 1]
        $confirmed | Should -BeOfType ([System.Management.Automation.Language.IfStatementAst])
        $confirmed.Clauses[0].Item1.Extent.Text | Should -BeExactly "`$poolState -ne 'Stopped'" -Because 'only a confirmed stop may reach the mirror'
        $confirmed.ElseClause | Should -BeNullOrEmpty
        $confirmed.Clauses[0].Item2.Statements[0].Extent.Text | Should -BeLike 'Write-Fail "*'
        $script:Cdt33Ast.Extent.Text | Should -Not -Match "poolState -eq 'Absent'" -Because 'an absent pool is no longer something to carry on past'
    }

    It 'runs the real region: a pool reported absent is refused before the mirror, a stopped one reaches it (behavioural)' {
        foreach ($name in 'Write-Step', 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction') {
            $fn = $script:Cdt33Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        $outer = $script:Cdt33Ast.Find({
                param($n)
                $n -is [System.Management.Automation.Language.TryStatementAst] -and
                @($n.Body.Statements | Where-Object { $_.Extent.Text -like 'Invoke-PlanOrAction "dotnet publish to staging*' }).Count -gt 0
            }, $true)
        $region = $outer.Extent.Text
        ${function:dotnet} = { New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null; $global:LASTEXITCODE = 0 }
        ${function:Resolve-ConfigDbTool} = { param($AppPath, [switch]$PlanOnly) $null = $AppPath, $PlanOnly; @{ Summary = 'tool' } }
        ${function:Test-IsSqliteConfigDbPresent} = { param($DbPath) $null = $DbPath; $false }
        # cdt-58's report, cdt-59's jobs read and cdt-32's check have their own tests; here they pass and
        # record nothing.
        ${function:Write-AppPoolSharingReport} = { param($Name, $PublishPath, $AppPath) $null = $Name, $PublishPath, $AppPath }
        ${function:Assert-NoActiveBulkJobsBeforeRecycle} = { param($ConfigDir, $AppPath) $null = $ConfigDir, $AppPath; 0 }
        ${function:Assert-AppPoolServesPath} = { param($Name, $PhysicalPath, $NestedNodes) $null = $Name, $PhysicalPath, $NestedNodes }
        ${function:Stop-AppPoolVerified} = { param($Name) $null = $Name; $script:cdt33Calls.Add('stop'); $script:cdt33StopResult }
        ${function:Invoke-RobocopyChecked} = { param($Arguments, $Description) $null = $Arguments, $Description; $script:cdt33Calls.Add('mirror') }
        ${function:Start-AppPoolVerified} = { param($Name) $null = $Name; $script:cdt33Calls.Add('start'); 'Started' }
        ${function:Write-DeploymentManifest} = { $script:cdt33Calls.Add('manifest') }

        $run = {
            param([string]$StopResult)
            $script:cdt33Calls = New-Object System.Collections.Generic.List[string]
            $script:cdt33StopResult = $StopResult
            $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt33_' + [guid]::NewGuid().ToString('N'))
            $publish = Join-Path $root 'publish'
            New-Item -ItemType Directory -Path $publish -Force | Out-Null
            # Read only by the lifted region.
            Set-Variable -Name PublishPath -Value $publish
            Set-Variable -Name configDir -Value (Join-Path $publish 'config')
            Set-Variable -Name stagingPath -Value "$publish.staging.x"
            Set-Variable -Name LogRoot -Value (Join-Path $root 'logs')
            Set-Variable -Name repoRoot -Value $root
            Set-Variable -Name AppPoolName -Value 'ExamplePool'
            Set-Variable -Name PlanOnly -Value $false
            Set-Variable -Name SkipConfigBackup -Value $false
            Set-Variable -Name configStorePlan -Value ([pscustomobject]@{ Path = $null; DbPath = (Join-Path $publish 'config\exchangeadmin.db'); Source = 'None' })
            $ErrorActionPreference = 'Stop'
            $thrown = $null
            try { . ([scriptblock]::Create($region)) } catch { $thrown = $_.Exception.Message }
            $left = Test-Path -LiteralPath "$publish.staging.x"
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
            [pscustomobject]@{ Thrown = $thrown; Calls = ($script:cdt33Calls -join ','); StagingLeft = $left }
        }

        $absent = & $run 'Absent' 6>$null
        $absent.Calls | Should -BeExactly 'stop' -Because 'a pool the run created but IIS reports absent must not be mirrored over'
        $absent.Thrown | Should -BeLike "App pool ExamplePool was reported 'Absent', not confirmed stopped*the publish folder is unchanged."
        $absent.StagingLeft | Should -BeFalse

        $stopped = & $run 'Stopped' 6>$null
        $stopped.Thrown | Should -BeNullOrEmpty
        $stopped.Calls | Should -BeExactly 'stop,mirror,start,manifest'
    }
}

Describe 'cdt-58: the installer names the IIS applications that stop with its pool' {
    # The checks before the stop asked only about -PublishPath, so an application the same pool serves
    # from elsewhere went down with the stop unannounced.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt58Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        foreach ($name in 'Write-Warn', 'Write-AppPoolSharingReport') {
            $fn = $script:Cdt58Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        # The installer's own import, so the report asks the real helper; IIS only through the probe.
        Import-Module (Join-Path $PSScriptRoot '..\..\tools\AppPoolControl.psm1') -Force
    }

    AfterAll {
        Remove-Module AppPoolControl -Force -ErrorAction SilentlyContinue
    }

    It 'names the others in one warning, says so when there are none, and only warns when IIS cannot be read' {
        # A script block value in $PSDefaultParameterValues is evaluated to produce the default, so each
        # case hands over a block that returns its probe; each probe records that it was consulted.
        $report = {
            param([scriptblock]$ProbeDefault)
            $script:cdt58Said = New-Object System.Collections.Generic.List[string]
            $script:cdt58Probed = 0
            ${function:Write-Host} = { param([Parameter(Position = 0)]$Object, $ForegroundColor) $null = $ForegroundColor; $script:cdt58Said.Add("$Object") }
            # Since cdt-59 the report reads the jobs of each other application whose folder is on disk;
            # that has its own tests (the cdt-59 Describe), so here it records nothing.
            ${function:Assert-NoActiveBulkJobsBeforeRecycle} = { param($ConfigDir, $AppPath) $null = $ConfigDir, $AppPath; 0 }
            $PSDefaultParameterValues = @{ 'Get-AppPoolOtherApplication:ApplicationsProbe' = $ProbeDefault }
            $thrown = $null
            try { Write-AppPoolSharingReport -Name 'ExamplePool' -PublishPath 'D:\example\publish' } catch { $thrown = $_.Exception.Message }
            [pscustomobject]@{ Thrown = $thrown; Said = @($script:cdt58Said); Probed = $script:cdt58Probed }
        }

        $alone = & $report {
            {
                $script:cdt58Probed++
                [pscustomobject]@{ Location = 'Example Site/ExampleApp'; ApplicationPool = 'ExamplePool'; PhysicalPath = 'D:\example\publish' }
                [pscustomobject]@{ Location = 'Other Site/'; ApplicationPool = 'OtherPool'; PhysicalPath = 'D:\example\other' }
            }
        }
        $alone.Probed | Should -Be 1 -Because "the test's probe is the one the report consulted"
        $alone.Thrown | Should -BeNullOrEmpty
        $alone.Said | Should -Be @("       App pool 'ExamplePool' serves no IIS application other than this instance at 'D:\example\publish': stopping it stops nothing else.") -Because 'another pool''s application does not stop with this one'

        $shared = & $report {
            {
                $script:cdt58Probed++
                [pscustomobject]@{ Location = 'Example Site/ExampleApp'; ApplicationPool = 'ExamplePool'; PhysicalPath = 'D:\example\publish' }
                [pscustomobject]@{ Location = 'Example Site/ExampleApp/api'; ApplicationPool = 'ExamplePool'; PhysicalPath = 'D:\example\publish\api' }
                [pscustomobject]@{ Location = 'Other Site/'; ApplicationPool = 'examplepool'; PhysicalPath = 'D:\example\other' }
                [pscustomobject]@{ Location = 'Example Site/Static'; ApplicationPool = 'ExamplePool'; PhysicalPath = '' }
            }
        }
        $shared.Probed | Should -Be 1
        $shared.Thrown | Should -BeNullOrEmpty -Because 'other applications in the pool are a warning, never a refusal'
        $shared.Said | Should -Be @("  !  App pool 'ExamplePool' also serves 2 other IIS application(s), which stop with it: Other Site/ with its files at 'D:\example\other'; Example Site/Static with its files at ''.") -Because 'the instance and what is inside its folder are not other applications; the folder check refuses the latter before the stop'

        $unreadable = & $report { { $script:cdt58Probed++; throw 'Access is denied' } }
        $unreadable.Probed | Should -Be 1
        $unreadable.Thrown | Should -BeNullOrEmpty -Because 'the folder check after it reads the same listing and refuses it before the stop'
        $unreadable.Said | Should -Be @("  !  Stopping app pool 'ExamplePool' may stop other IIS applications too, and their active bulk jobs are not read: Cannot read the IIS sites and applications, so the applications app pool 'ExamplePool' serves besides the one at 'D:\example\publish' cannot be listed: Access is denied")
    }

    It 'is a step of its own right before the folder check, and the one caller of the shared helper (AST)' {
        $check = $script:Cdt58Ast.Find({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.Extent.Text -like 'Invoke-PlanOrAction "Confirm that IIS serves *' }, $true)
        $check | Should -Not -BeNullOrEmpty
        $statements = @($check.Parent.Parent.Statements)
        $checkAt = [array]::IndexOf($statements, $check.Parent)
        $checkAt | Should -BeGreaterThan 0
        $step = $statements[$checkAt - 1].PipelineElements[0]
        $step.GetCommandName() | Should -BeExactly 'Invoke-PlanOrAction' -Because 'the report is a step, so a plan prints it and runs nothing (Invariant 4)'
        $step.CommandElements[1].Extent.Text | Should -BeExactly '"Name the IIS applications app pool $AppPoolName serves besides $PublishPath, which stop with it, and warn about the active bulk jobs the stop interrupts, theirs and this instance''s"'
        $body = @($step.CommandElements[2].ScriptBlock.EndBlock.Statements)
        $body[0].Extent.Text | Should -BeExactly 'Write-AppPoolSharingReport -Name $AppPoolName -PublishPath $PublishPath -AppPath $stagingPath' -Because 'the report opens the step; since cdt-59 it reads the others'' jobs with the staged build, and this instance''s own follow (the cdt-59 Describe)'
        @($script:Cdt58Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Write-AppPoolSharingReport' }, $true)).Count |
            Should -Be 1 -Because 'the installer stops one pool, once'
        $helper = @($script:Cdt58Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Get-AppPoolOtherApplication' }, $true))
        $helper.Count | Should -Be 1 -Because 'the report is the only caller, and it asks the shared module'
        $sharing = $script:Cdt58Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Write-AppPoolSharingReport' }, $true)
        $helper[0].Extent.StartOffset | Should -BeGreaterThan $sharing.Extent.StartOffset
        $helper[0].Extent.EndOffset | Should -BeLessThan $sharing.Extent.EndOffset
    }
}

Describe 'cdt-59: the installer warns about the active bulk jobs its stop interrupts, its own instance''s and the other applications''' {
    # The installer read no bulk jobs before it stopped the pool - neither its own instance's nor those of
    # the other applications the pool serves - so the stop interrupted them without a word.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt59Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        foreach ($name in 'Write-Step', 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction', 'Write-AppPoolSharingReport') {
            $fn = $script:Cdt59Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        # The installer's own import, so the report asks the real helper; IIS only through the probe.
        Import-Module (Join-Path $PSScriptRoot '..\..\tools\AppPoolControl.psm1') -Force
        # A drive letter this host does not have, so that an application IIS still names on it can be
        # listed. Join-Path throws on such a drive (checked in the test that uses it).
        $inUse = @([System.IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1).ToUpperInvariant() })
        $inUse += @(Get-PSDrive -PSProvider FileSystem | ForEach-Object { $_.Name.ToUpperInvariant() })
        $script:Cdt59MissingDrive = @('Q', 'R', 'S', 'T', 'U', 'V', 'W', 'Y', 'Z', 'J', 'K', 'L', 'M', 'N', 'O', 'P' | Where-Object { $inUse -notcontains $_ })[0]

        # Every line said and every call made, in one list, in order. The jobs check is a stand-in: what
        # it reads and prints is JobStateWarning.Tests.ps1's.
        $script:cdt59Events = New-Object System.Collections.Generic.List[string]
        ${function:Write-Host} = { param([Parameter(Position = 0)]$Object, $ForegroundColor) $null = $ForegroundColor; $script:cdt59Events.Add("said: $Object") }
        ${function:Assert-NoActiveBulkJobsBeforeRecycle} = { param($ConfigDir, $AppPath) $script:cdt59Events.Add("jobs($ConfigDir|$AppPath)"); 0 }

        # The real region from the publish to the restart check, as cdt-32's test runs it, with the real
        # report and module; the build, the folder check, the stop, the mirror and the restart stubbed.
        $outer = $script:Cdt59Ast.Find({
                param($n)
                $n -is [System.Management.Automation.Language.TryStatementAst] -and
                @($n.Body.Statements | Where-Object { $_.Extent.Text -like 'Invoke-PlanOrAction "dotnet publish to staging*' }).Count -gt 0
            }, $true)
        if ($null -eq $outer) { throw 'the installer has no try around its publish' }
        $script:Cdt59Region = $outer.Extent.Text
        ${function:dotnet} = { New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null; $global:LASTEXITCODE = 0 }
        ${function:Resolve-ConfigDbTool} = { param($AppPath, [switch]$PlanOnly) $null = $AppPath, $PlanOnly; @{ Summary = 'tool' } }
        ${function:Test-IsSqliteConfigDbPresent} = { param($DbPath) $null = $DbPath; $false }
        ${function:Assert-AppPoolServesPath} = { param($Name, $PhysicalPath, $NestedNodes) $null = $Name, $PhysicalPath, $NestedNodes; $script:cdt59Events.Add('serves') }
        ${function:Stop-AppPoolVerified} = { param($Name) $script:cdt59Events.Add("stop($Name)"); 'Stopped' }
        ${function:Invoke-RobocopyChecked} = { param($Arguments, $Description) $null = $Arguments, $Description; $script:cdt59Events.Add('mirror') }
        ${function:Start-AppPoolVerified} = { param($Name) $null = $Name; $script:cdt59Events.Add('start'); 'Started' }
        ${function:Write-DeploymentManifest} = { $script:cdt59Events.Add('manifest') }

        function Invoke-Cdt59Region {
            param([bool]$Plan, [string]$Root)
            $publish = Join-Path $Root 'publish'
            New-Item -ItemType Directory -Path $publish -Force | Out-Null
            # Read only by the lifted region.
            Set-Variable -Name PublishPath -Value $publish
            Set-Variable -Name stagingPath -Value "$publish.staging.x"
            Set-Variable -Name configDir -Value (Join-Path $publish 'config')
            Set-Variable -Name LogRoot -Value (Join-Path $Root 'logs')
            Set-Variable -Name repoRoot -Value $Root
            Set-Variable -Name AppPoolName -Value 'ExamplePool'
            Set-Variable -Name PlanOnly -Value $Plan
            Set-Variable -Name SkipConfigBackup -Value $false
            Set-Variable -Name configStorePlan -Value ([pscustomobject]@{ Path = $null; DbPath = (Join-Path $publish 'config\exchangeadmin.db'); Source = 'None' })
            $ErrorActionPreference = 'Stop'
            $thrown = $null
            try { . ([scriptblock]::Create($script:Cdt59Region)) } catch { $thrown = $_.Exception.Message }
            [pscustomobject]@{ Thrown = $thrown; Publish = $publish }
        }
    }

    AfterAll {
        Remove-Module AppPoolControl -Force -ErrorAction SilentlyContinue
    }

    BeforeEach {
        $script:cdt59Events.Clear()
    }

    It 'reads the active bulk jobs of each other application whose folder is on disk, from its own config folder with the staged build' {
        $reports = Join-Path $TestDrive 'reports'
        $archive = Join-Path $TestDrive 'archive'
        New-Item -ItemType Directory -Path $reports, $archive -Force | Out-Null
        # A script block value in $PSDefaultParameterValues is evaluated to produce the default, so the
        # probe is handed over wrapped in a block that returns it, and it records that it was consulted.
        $PSDefaultParameterValues = @{
            'Get-AppPoolOtherApplication:ApplicationsProbe' = {
                {
                    $script:cdt59Events.Add('probe')
                    [pscustomobject]@{ Location = 'Example Site/ExampleApp'; ApplicationPool = 'ExamplePool'; PhysicalPath = 'D:\example\publish' }
                    [pscustomobject]@{ Location = 'Web/reports'; ApplicationPool = 'ExamplePool'; PhysicalPath = $reports }
                    [pscustomobject]@{ Location = 'Web/archive'; ApplicationPool = 'examplepool'; PhysicalPath = $archive }
                    [pscustomobject]@{ Location = 'Elsewhere/'; ApplicationPool = 'OtherPool'; PhysicalPath = $reports }
                }
            }
        }

        { Write-AppPoolSharingReport -Name 'ExamplePool' -PublishPath 'D:\example\publish' -AppPath 'D:\example\publish.staging.x' } | Should -Not -Throw
        @($script:cdt59Events | Where-Object { $_ -eq 'probe' }).Count | Should -Be 1 -Because "the test's probe is the one the report consulted"
        @($script:cdt59Events | Where-Object { $_ -like 'said: *  !  *' }) |
            Should -Be @("said:   !  App pool 'ExamplePool' also serves 2 other IIS application(s), which stop with it: Web/reports with its files at '$reports'; Web/archive with its files at '$archive'.") -Because 'the instance and the other pool''s application are not other applications of this pool'
        @($script:cdt59Events | Where-Object { $_ -like 'jobs(*' }) |
            Should -Be @("jobs($reports\config|D:\example\publish.staging.x)", "jobs($archive\config|D:\example\publish.staging.x)") -Because 'each one on disk is read from its own config folder, with the build this run publishes, and nothing else is read'
        $script:cdt59Events.IndexOf("said:        Active bulk jobs of IIS application Web/reports, with its files at '$reports', which stops with the pool:") |
            Should -BeLessThan $script:cdt59Events.IndexOf("jobs($reports\config|D:\example\publish.staging.x)") -Because 'each read is introduced by the application it is for'
    }

    It 'names an application with no folder, a folder that is gone and one on a drive this host lacks, reads none of their jobs, and does not throw' {
        $script:Cdt59MissingDrive | Should -Not -BeNullOrEmpty -Because 'the test needs a drive letter this host does not have'
        $lost = "$($script:Cdt59MissingDrive):\lost"
        { Join-Path $lost 'config' -ErrorAction Stop } | Should -Throw -Because "the drive '$($script:Cdt59MissingDrive):' does not exist here, which is the case the on-disk guard is for"
        $gone = Join-Path $TestDrive 'gone'
        $PSDefaultParameterValues = @{
            'Get-AppPoolOtherApplication:ApplicationsProbe' = {
                {
                    $script:cdt59Events.Add('probe')
                    [pscustomobject]@{ Location = 'Other/'; ApplicationPool = 'ExamplePool'; PhysicalPath = '' }
                    [pscustomobject]@{ Location = 'Other/gone'; ApplicationPool = 'ExamplePool'; PhysicalPath = $gone }
                    [pscustomobject]@{ Location = 'Other/lost'; ApplicationPool = 'ExamplePool'; PhysicalPath = $lost }
                }
            }
        }
        # As the installer runs.
        $ErrorActionPreference = 'Stop'

        { Write-AppPoolSharingReport -Name 'ExamplePool' -PublishPath 'D:\example\publish' -AppPath 'D:\example\publish.staging.x' } |
            Should -Not -Throw -Because 'a folder that is not there is named and skipped; it must not turn the warning into a refusal'
        $script:cdt59Events | Should -Contain 'probe'
        @($script:cdt59Events | Where-Object { $_ -like 'said: *  !  *' }) |
            Should -Be @("said:   !  App pool 'ExamplePool' also serves 3 other IIS application(s), which stop with it: Other/ with its files at ''; Other/gone with its files at '$gone'; Other/lost with its files at '$lost'.") -Because 'each is named, its folder on disk or not'
        @($script:cdt59Events | Where-Object { $_ -like 'jobs(*' -or $_ -like 'said: *Active bulk jobs*' }) | Should -BeNullOrEmpty -Because 'none of them holds a jobs database to read'
    }

    It 'reads this instance''s own active bulk jobs in the same step, after the others'' and before the folder check and the stop, with the staged build, and refuses nothing (behavioural)' {
        $root = Join-Path $TestDrive 'own'
        $reports = Join-Path $TestDrive 'own-reports'
        New-Item -ItemType Directory -Path $reports -Force | Out-Null
        $lost = "$($script:Cdt59MissingDrive):\lost"
        $PSDefaultParameterValues = @{
            'Get-AppPoolOtherApplication:ApplicationsProbe' = {
                {
                    $script:cdt59Events.Add('probe')
                    [pscustomobject]@{ Location = 'Example Site/ExampleApp'; ApplicationPool = 'ExamplePool'; PhysicalPath = (Join-Path $root 'publish') }
                    [pscustomobject]@{ Location = 'Web/reports'; ApplicationPool = 'ExamplePool'; PhysicalPath = $reports }
                    [pscustomobject]@{ Location = 'Other/lost'; ApplicationPool = 'ExamplePool'; PhysicalPath = $lost }
                }
            }
        }

        $result = Invoke-Cdt59Region -Plan $false -Root $root
        $result.Thrown | Should -BeNullOrEmpty -Because 'active bulk jobs, and an application on a drive this host lacks, are warnings, never a refusal'
        $publish = $result.Publish
        @($script:cdt59Events | Where-Object { $_ -notlike 'said: *' }) |
            Should -Be @('probe', "jobs($reports\config|$publish.staging.x)", "jobs($publish\config|$publish.staging.x)", 'serves', 'stop(ExamplePool)', 'mirror', 'start', 'manifest') -Because 'the others'' jobs, then this instance''s own from its config folder, are read with the build this run published, before the folder check and the stop'
        @($script:cdt59Events | Where-Object { $_ -like 'said: *  !  *' }) |
            Should -Be @("said:   !  App pool 'ExamplePool' also serves 2 other IIS application(s), which stop with it: Web/reports with its files at '$reports'; Other/lost with its files at '$lost'.")
    }

    It 'in a plan prints the step''s one line and reads nothing: no IIS listing, and no jobs, its own or theirs' {
        $PSDefaultParameterValues = @{ 'Get-AppPoolOtherApplication:ApplicationsProbe' = { { $script:cdt59Events.Add('probe') } } }

        $result = Invoke-Cdt59Region -Plan $true -Root (Join-Path $TestDrive 'plan')
        $result.Thrown | Should -BeNullOrEmpty
        @($script:cdt59Events | Where-Object { $_ -eq 'probe' -or $_ -like 'jobs(*' -or $_ -eq 'serves' -or $_ -like 'stop(*' }) | Should -BeNullOrEmpty -Because 'a plan reads nothing (Invariant 4)'
        @($script:cdt59Events | Where-Object { $_ -like 'said: PLAN Name the IIS applications*' }) |
            Should -Be @("said: PLAN Name the IIS applications app pool ExamplePool serves besides $($result.Publish), which stop with it, and warn about the active bulk jobs the stop interrupts, theirs and this instance's") -Because 'the plan shows the step, once'
    }

    It 'imports the module beside it, as it imports AppPoolControl.psm1, and reads its own jobs as the last statement of the report step (AST)' {
        $imports = @($script:Cdt59Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Import-Module' -and $n.Extent.Text -like '*JobStateWarning.psm1*' }, $true))
        $imports.Count | Should -Be 1
        $imports[0].Extent.Text | Should -BeExactly 'Import-Module (Join-Path $PSScriptRoot ''JobStateWarning.psm1'') -Force' -Because 'a sibling in tools\, imported as AppPoolControl.psm1 is (cdt-48; Architectural Invariant 1)'
        @($script:Cdt59Ast.EndBlock.Statements) | Should -Contain $imports[0].Parent -Because 'imported at script level, unconditionally'
        $appPool = @($script:Cdt59Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Import-Module' -and $n.Extent.Text -like '*AppPoolControl.psm1*' }, $true))
        $appPool.Count | Should -Be 1
        $imports[0].Extent.StartOffset | Should -BeGreaterThan $appPool[0].Extent.StartOffset

        $check = $script:Cdt59Ast.Find({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.Extent.Text -like 'Invoke-PlanOrAction "Confirm that IIS serves *' }, $true)
        $check | Should -Not -BeNullOrEmpty
        $statements = @($check.Parent.Parent.Statements)
        $step = $statements[[array]::IndexOf($statements, $check.Parent) - 1].PipelineElements[0]
        $step.GetCommandName() | Should -BeExactly 'Invoke-PlanOrAction' -Because 'the jobs are read in a step, so a plan prints it and reads nothing (Invariant 4)'
        $body = @($step.CommandElements[2].ScriptBlock.EndBlock.Statements)
        $body.Count | Should -Be 2 -Because 'the step is the report and this instance''s own jobs, and nothing else'
        $body[1].Extent.Text | Should -BeExactly 'Assert-NoActiveBulkJobsBeforeRecycle -ConfigDir $configDir -AppPath $stagingPath | Out-Null' -Because 'this instance''s jobs are in its publish folder''s config, read with the staged build, and only warned about'
        $imports[0].Extent.StartOffset | Should -BeLessThan $step.Extent.StartOffset

        $jobs = @($script:Cdt59Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Assert-NoActiveBulkJobsBeforeRecycle' }, $true))
        $jobs.Count | Should -Be 2 -Because 'one in the report, for each other application on disk, and one for this instance'
        $sharing = $script:Cdt59Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Write-AppPoolSharingReport' }, $true)
        @($jobs | Where-Object { $_.Extent.StartOffset -gt $sharing.Extent.StartOffset -and $_.Extent.EndOffset -lt $sharing.Extent.EndOffset }).Count | Should -Be 1
        @($jobs | Where-Object { $_.Extent.Text -match '-PlanOnly' }).Count | Should -Be 0 -Because 'a plan reads no jobs'
    }
}

Describe 'cdt-34: a relative -PublishPath or -LogRoot resolves where the operator is' {
    # [System.IO.Path]::GetFullPath resolves against the PROCESS directory, which Set-Location does
    # not move, so a relative path landed under wherever the PowerShell process had started.

    BeforeAll {
        $tokens = $null
        $errors = $null
        $script:Cdt34Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        foreach ($name in 'Write-Fail', 'Assert-SafeDirectoryPath') {
            $fn = $script:Cdt34Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }
    }

    It 'resolves a relative path against the current location, and leaves an absolute one as it was' {
        $loc = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt34_' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $loc -Force | Out-Null
        Push-Location -LiteralPath $loc
        try {
            [Environment]::CurrentDirectory | Should -Not -Be $loc -Because 'the trap is set: the process directory is elsewhere'
            Assert-SafeDirectoryPath 'site' 'PublishPath' | Should -BeExactly (Join-Path $loc 'site')
            Assert-SafeDirectoryPath '.\a\..\b' 'LogRoot' | Should -BeExactly (Join-Path $loc 'b')
            Assert-SafeDirectoryPath 'D:\apps\App\' 'PublishPath' | Should -BeExactly 'D:\apps\App'
            { Assert-SafeDirectoryPath 'C:\' 'PublishPath' } | Should -Throw -ExpectedMessage '*cannot be a drive root*'
        } finally {
            Pop-Location
            Remove-Item -LiteralPath $loc -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'refuses a path of another provider than the FileSystem, which GetFullPath would turn into a folder' {
        foreach ($other in 'HKLM:\Software\Example', 'Env:\Example') {
            { Assert-SafeDirectoryPath $other 'PublishPath' } | Should -Throw -ExpectedMessage "PublishPath '$other' is not a folder on disk*" -Because "$other is not a FileSystem path"
        }
    }

    It 'a -PlanOnly run from another location plans the folders under it and creates nothing (Windows PowerShell 5.1)' {
        $loc = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt34_' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $loc -Force | Out-Null
        $alias = 'cdt34' + [guid]::NewGuid().ToString('N').Substring(0, 12)
        try {
            $command = "Set-Location -LiteralPath '$loc'; & '$((Resolve-Path $script:InstallerPath).Path)' -PlanOnly -NonInteractive -PublishPath 'site' -LogRoot 'logs' -AppAlias '$alias' -AppPoolName '$alias' -AdminGroups 'CONTOSO\Exchange Admins'"
            $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command $command 2>&1
            $exitCode = $LASTEXITCODE
            $text = @($out | ForEach-Object { "$_" }) -join "`n"
            $exitCode | Should -Be 0 -Because $text
            # Windows PowerShell may wrap long lines; compare with whitespace removed.
            $flat = $text -replace '\s+', ''
            $publishLine = ('Publish : ' + (Join-Path $loc 'site')) -replace '\s+', ''
            $logLine = ('Log root : ' + (Join-Path $loc 'logs')) -replace '\s+', ''
            $flat | Should -Match ([regex]::Escape($publishLine)) -Because 'the publish folder is planned where the operator is'
            $flat | Should -Match ([regex]::Escape($logLine))
            $text | Should -Match 'Plan only\. No changes were made\.'
            @(Get-ChildItem -LiteralPath $loc -Force).Count | Should -Be 0 -Because 'a plan creates nothing'
        } finally {
            Remove-Item -LiteralPath $loc -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Describe 'cdt-37: -ConfigStorePath takes the forward-slash form the app takes, and is written with backslashes' {
    # The installer validated -ConfigStorePath with its own copy of the old writers' rule - a drive
    # letter, a colon and a BACKSLASH - so D:/... was refused although the app opens it and the
    # scripts' reader reads that key back (cdt-30). It now asks the module that holds the one copy.

    BeforeAll {
        Import-Module (Join-Path $PSScriptRoot '..\..\tools\SqliteConfigBackup.psm1') -Force
        $tokens = $null
        $errors = $null
        $script:Cdt37Ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$tokens, [ref]$errors)
        foreach ($name in 'Write-Fail', 'Assert-LocalAbsoluteFilePath') {
            $fn = $script:Cdt37Ast.Find({
                    param($n)
                    $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name
                }, $true)
            if ($null -eq $fn) { throw "the installer defines no function $name" }
            . ([scriptblock]::Create($fn.Extent.Text))
        }

        function Invoke-InstallerPlan {
            # A real -PlanOnly run under Windows PowerShell 5.1, the installer's runtime, on a fresh
            # publish folder: the first configuration of a shared database.
            param([string]$Installer, [string]$Root, [string]$ConfigStorePath)
            $alias = 'cdt37' + [guid]::NewGuid().ToString('N').Substring(0, 12)
            $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Installer `
                -PlanOnly -NonInteractive -ConfigStorePath $ConfigStorePath -PublishPath (Join-Path $Root 'publish') -LogRoot (Join-Path $Root 'logs') `
                -AppAlias $alias -AppPoolName $alias -AdminGroups 'CONTOSO\Exchange Admins' 2>&1
            $text = @($out | ForEach-Object { "$_" }) -join "`n"
            return [pscustomobject]@{
                ExitCode = $LASTEXITCODE
                Text     = $text
                # Windows PowerShell may wrap a long line at the console width; compare with
                # whitespace removed (no path here holds a blank).
                Flat     = $text -replace '\s+', ''
            }
        }

        # Paths and contents, as the cdt-11 plan-mode test snapshots them.
        $script:Cdt37Snapshot = {
            param($Root)
            @(Get-ChildItem -LiteralPath $Root -Recurse -Force | Sort-Object FullName | ForEach-Object {
                    if ($_.PSIsContainer) { '{0}|dir' -f $_.FullName.Substring($Root.Length) }
                    else { '{0}|{1}|{2}' -f $_.FullName.Substring($Root.Length), $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
                }) -join "`n"
        }
    }

    It 'accepts <Value> (<Form>)' -TestCases @(
        @{ Form = 'forward slashes'; Value = 'D:/inetpub/ExchangeAdminWebShared/config/exchangeadmin.db' }
        @{ Form = 'backslashes'; Value = 'D:\inetpub\ExchangeAdminWebShared\config\exchangeadmin.db' }
        @{ Form = 'mixed'; Value = 'D:\shared/config/exchangeadmin.db' }
        @{ Form = 'lower-case drive, forward slashes'; Value = 'd:/x/exchangeadmin.db' }
    ) {
        { Assert-LocalAbsoluteFilePath -Path $Value -Name 'ConfigStorePath' } | Should -Not -Throw -Because 'the app opens it and the read side reads it back'
    }

    It 'refuses <Form>, saying why and naming the value' -TestCases @(
        @{ Form = 'a UNC path'; Value = '\\server\share\exchangeadmin.db'; Says = 'must be a local path, not a network share' }
        @{ Form = 'a UNC path with forward slashes'; Value = '//server/share/exchangeadmin.db'; Says = 'must be a local path, not a network share' }
        @{ Form = 'a UNC path with mixed separators'; Value = '\/server/share/exchangeadmin.db'; Says = 'must be a local path, not a network share' }
        @{ Form = 'a UNC path with mixed separators the other way'; Value = '/\server\share\exchangeadmin.db'; Says = 'must be a local path, not a network share' }
        @{ Form = 'a relative path'; Value = 'config\exchangeadmin.db'; Says = 'must be an absolute local file path' }
        @{ Form = 'a relative path with forward slashes'; Value = 'config/exchangeadmin.db'; Says = 'must be an absolute local file path' }
        @{ Form = 'a drive-relative path'; Value = 'D:exchangeadmin.db'; Says = 'must be an absolute local file path' }
        @{ Form = 'a rooted path without a drive'; Value = '/config/exchangeadmin.db'; Says = 'must be an absolute local file path' }
        @{ Form = 'an NT-namespace UNC path'; Value = '\??\UNC\server\share\exchangeadmin.db'; Says = 'must be an absolute local file path' }
        @{ Form = 'a non-ASCII drive letter (U+212A KELVIN SIGN)'; Value = ([string][char]0x212A + ':\x.db'); Says = 'must be an absolute local file path' }
    ) {
        $err = $null
        try { Assert-LocalAbsoluteFilePath -Path $Value -Name 'ConfigStorePath' } catch { $err = $_ }
        $err | Should -Not -BeNullOrEmpty -Because "the installer must not write $Form"
        "$err".Contains("ConfigStorePath $Says") | Should -BeTrue -Because "the refusal names the parameter and says why ($Says): $err"
        "$err".Contains($Value) | Should -BeTrue -Because 'and names the value'
    }

    It 'makes the module''s call on every value, holds no rule of its own, asks only after the import, and writes the backslash spelling (AST)' {
        foreach ($value in @('D:\a\b.db', 'D:/a/b.db', 'z:/a', ' D:/x.db', 'D:', 'D:x', 'x', '\x', '/x', '\\s\h', '//s/h', '\/s/h', '/\s\h',
                '\\?\D:\x', '\\.\D:\x', '\??\D:\x', '\??\UNC\s\h', '1:\x', 'DD:\x', ':\x', ([string][char]0x212A + ':\x'))) {
            $accepted = $true
            try { Assert-LocalAbsoluteFilePath -Path $value -Name 'ConfigStorePath' } catch { $accepted = $false }
            $accepted | Should -Be ((Get-ConfigStorePathForm -Value $value) -eq 'Local') -Because "the installer writes exactly what the module reads back and the app opens ('$value')"
        }

        $fn = $script:Cdt37Ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Assert-LocalAbsoluteFilePath' }, $true)
        @($fn.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Get-ConfigStorePathForm' }, $true)).Count |
            Should -Be 1 -Because 'the rule is the module''s'
        $ownTests = @($fn.FindAll({
                    param($n)
                    ($n -is [System.Management.Automation.Language.BinaryExpressionAst] -and "$($n.Operator)" -match 'match|like') -or
                    ($n -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Member.Extent.Text -in @('StartsWith', 'IsPathFullyQualified', 'IsPathRooted'))
                }, $true))
        $ownTests.Count | Should -Be 0 -Because ('a copy of the rule here is what refused D:/...: ' + (@($ownTests | ForEach-Object { $_.Extent.Text }) -join ', '))

        $commands = @($script:Cdt37Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true))
        $import = @($commands | Where-Object { $_.GetCommandName() -eq 'Import-Module' -and $_.Extent.Text -like '*SqliteConfigBackup.psm1*' })
        $validate = @($commands | Where-Object { $_.Extent.Text -eq "Assert-LocalAbsoluteFilePath -Path `$ConfigStorePath -Name 'ConfigStorePath'" })
        $import.Count | Should -Be 1
        $validate.Count | Should -Be 1
        $import[0].Extent.EndOffset | Should -BeLessThan $validate[0].Extent.StartOffset -Because 'the module must be loaded before the check asks it'
        $statements = @($validate[0].Parent.Parent.Statements)
        $next = $statements[[array]::IndexOf($statements, $validate[0].Parent) + 1]
        $next.Extent.Text | Should -BeExactly '$ConfigStorePath = [System.IO.Path]::GetFullPath($ConfigStorePath)' -Because 'the accepted value is normalised before anything uses it'
        $ConfigStorePath = 'D:/inetpub/ExchangeAdminWebShared/config/exchangeadmin.db'
        . ([scriptblock]::Create($next.Extent.Text))
        $ConfigStorePath | Should -BeExactly 'D:\inetpub\ExchangeAdminWebShared\config\exchangeadmin.db' -Because 'D:/... is written as D:\...'
    }

    It 'a -PlanOnly first configuration given a forward-slash -ConfigStorePath reports and plans the backslash spelling, and creates nothing (Windows PowerShell 5.1)' {
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt37_' + [guid]::NewGuid().ToString('N'))
        $shared = Join-Path $root 'shared\exchangeadmin.db'
        New-Item -ItemType Directory -Path (Join-Path $root 'publish'), (Split-Path -Parent $shared) -Force | Out-Null
        Set-Content -LiteralPath $shared -Value 'placeholder' -Encoding ascii
        $forward = $shared.Replace('\', '/')
        # The spelling the installer derives: GetFullPath, which also expands an 8.3 short name in
        # the temporary folder's path, as it does in the installer.
        $expected = [System.IO.Path]::GetFullPath($shared)
        $appSettings = Join-Path ([System.IO.Path]::GetFullPath((Join-Path $root 'publish'))) 'appsettings.json'
        try {
            $before = & $script:Cdt37Snapshot $root
            $run = Invoke-InstallerPlan -Installer (Resolve-Path $script:InstallerPath).Path -Root $root -ConfigStorePath $forward
            $run.ExitCode | Should -Be 0 -Because $run.Text
            $run.Flat | Should -Match ([regex]::Escape(("Config DB   : $expected (shared, from -ConfigStorePath)" -replace '\s+', '')))
            $run.Flat | Should -Match ([regex]::Escape(("PLAN Write appsettings.json at $appSettings with ConfigStore:Path = $expected" -replace '\s+', '')))
            $run.Flat.Contains($forward) | Should -BeFalse -Because 'what the plan shows is what the run writes: the backslash spelling, never the one typed'
            $run.Text | Should -Match 'Plan only\. No changes were made\.'
            & $script:Cdt37Snapshot $root | Should -BeExactly $before -Because 'a plan creates and changes nothing'
        } finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'a -PlanOnly run given <Form> -ConfigStorePath is refused before anything, saying why (Windows PowerShell 5.1)' -TestCases @(
        @{ Form = 'a UNC'; Value = '\\server\share\exchangeadmin.db'; Says = 'ConfigStorePath must be a local path, not a network share' }
        @{ Form = 'a relative'; Value = 'config\exchangeadmin.db'; Says = 'ConfigStorePath must be an absolute local file path' }
    ) {
        $root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt37_' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path (Join-Path $root 'publish') -Force | Out-Null
        try {
            $before = & $script:Cdt37Snapshot $root
            $run = Invoke-InstallerPlan -Installer (Resolve-Path $script:InstallerPath).Path -Root $root -ConfigStorePath $Value
            $run.ExitCode | Should -Not -Be 0 -Because 'a plan must not complete over a value the run refuses'
            $run.Flat | Should -Match ([regex]::Escape(($Says -replace '\s+', '')))
            $run.Text | Should -Not -Match 'Plan only\. No changes were made\.'
            & $script:Cdt37Snapshot $root | Should -BeExactly $before -Because 'the refusal comes before anything is written'
        } finally {
            Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Describe 'sweep item 39: -NarrowPublishAcl replaces the publish folder''s ACL and reads it back' {
    # The real Set-NarrowPublishAcl and its helpers, lifted from the installer, with icacls and the
    # read-back stubbed: no ACL on this host is changed or read.
    BeforeAll {
        $ast = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $script:InstallerPath).Path, [ref]$null, [ref]$null)
        foreach ($name in 'Write-Ok', 'Write-Plan', 'Write-Fail', 'Invoke-PlanOrAction', 'Set-NarrowPublishAcl') {
            $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        $script:S39Ast = $ast

        function Invoke-S39Narrow {
            param([bool]$Plan = $false, [object[]]$Exposure = @(), [int]$FailOn = -1, [string]$Identity = 'IIS AppPool\Example')
            $script:S39Calls = New-Object System.Collections.Generic.List[string]
            $script:S39Exposure = $Exposure
            $script:S39FailOn = $FailOn
            Set-Item -Path function:icacls -Value {
                $script:S39Calls.Add("icacls $($args -join ' ')")
                $global:LASTEXITCODE = if ($script:S39Calls.Count -eq $script:S39FailOn) { 5 } else { 0 }
            }
            Set-Item -Path function:Get-ToolFolderWriteExposure -Value { param($Path) $script:S39Calls.Add("read back $Path"); $script:S39Exposure }
            Set-Item -Path function:Format-ToolFolderWriteExposure -Value { param($Findings) ($Findings | ForEach-Object { "$($_.Principal) $($_.Rights)" }) -join '; ' }
            Set-Variable -Name PlanOnly -Value $Plan
            $folder = Join-Path $TestDrive ('publish_' + [guid]::NewGuid().ToString('N'))
            $thrown = $null
            $out = $null
            try { $out = Set-NarrowPublishAcl -Path $folder -Identity $Identity 6>&1 | Out-String } catch { $thrown = $_.Exception.Message }
            [pscustomobject]@{ Calls = @($script:S39Calls); Thrown = $thrown; Out = $out; Folder = $folder }
        }
    }

    It 'grants exactly the intended set with /grant:r, then removes inheritance, then reads the ACL back' {
        $r = Invoke-S39Narrow
        $r.Thrown | Should -BeNullOrEmpty
        $r.Calls | Should -Be @(
            "icacls $($r.Folder) /grant:r *S-1-5-32-544:(OI)(CI)F",
            "icacls $($r.Folder) /grant:r *S-1-5-18:(OI)(CI)F",
            "icacls $($r.Folder) /grant:r IIS AppPool\Example:(OI)(CI)RX",
            "icacls $($r.Folder) /inheritance:r",
            "read back $($r.Folder)")
        $r.Out | Should -Match 'narrowed and read back'
    }

    It 'refuses, naming them, when anyone else can still change the code after narrowing' {
        $r = Invoke-S39Narrow -Exposure @([pscustomobject]@{ Principal = 'NT AUTHORITY\Authenticated Users'; Rights = 'Modify' })
        $r.Thrown | Should -Match 'others can still change the code there: NT AUTHORITY\\Authenticated Users Modify'
    }

    It 'stops at a failed grant, before inheritance is removed' {
        $r = Invoke-S39Narrow -FailOn 2
        $r.Thrown | Should -Match 'icacls failed \(exit 5\) granting NT AUTHORITY\\SYSTEM'
        $r.Calls.Count | Should -Be 2
    }

    It 'refuses an empty identity before any icacls call' {
        $r = Invoke-S39Narrow -Identity ' '
        $r.Thrown | Should -Match 'empty identity'
        $r.Calls | Should -BeNullOrEmpty
    }

    It 'prints the intended ACL in a plan and changes and reads nothing' {
        $r = Invoke-S39Narrow -Plan $true
        $r.Calls | Should -BeNullOrEmpty
        $r.Out | Should -Match ([regex]::Escape('Narrow the ACL of'))
        $r.Out | Should -Match ([regex]::Escape('BUILTIN\Administrators (OI)(CI)F, NT AUTHORITY\SYSTEM (OI)(CI)F, IIS AppPool\Example (OI)(CI)RX'))
        Test-Path -LiteralPath $r.Folder | Should -BeFalse
    }

    It 'is what -NarrowPublishAcl runs for the publish folder, and the default still grants Modify (AST)' {
        $narrowIf = $script:S39Ast.Find({ param($n) $n -is [System.Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -eq '$NarrowPublishAcl' -and $n.Clauses[0].Item2.Extent.Text -match 'Set-NarrowPublishAcl' }, $true)
        $narrowIf | Should -Not -BeNullOrEmpty
        $narrowIf.Clauses[0].Item2.Extent.Text | Should -Match 'Set-NarrowPublishAcl -Path \$PublishPath -Identity \$appPoolIdentity'
        $narrowIf.Clauses[0].Item2.Extent.Text | Should -Not -Match 'Set-DirectoryAcl'
        $narrowIf.ElseClause.Extent.Text | Should -Match 'Set-DirectoryAcl -Path \$PublishPath -Identity \$appPoolIdentity -Rights \$publishRights'
    }
}

Describe 'the installer''s robocopy runner fails every exit code outside 0 to 7' {
    # Only 0 to 7 are robocopy's success codes. A robocopy that crashed can come back with a
    # negative code (-1073741819 is an access violation), and must fail as 8 and above do. The
    # runner and the console helpers it calls are lifted from the installer and run with robocopy
    # stood in; nothing is copied.
    BeforeAll {
        $script:RobocopyAst = [System.Management.Automation.Language.Parser]::ParseFile(
            (Resolve-Path $script:InstallerPath).Path, [ref]$null, [ref]$null)
    }

    It 'pins the rule in the runner' {
        $fn = $script:RobocopyAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-RobocopyChecked' }, $true)
        $fn | Should -Not -BeNullOrEmpty
        $fn.Extent.Text | Should -Match '\$exitCode\s+-lt\s+0\s+-or\s+\$exitCode\s+-ge\s+8'
    }

    It 'runs the runner: a crashed robocopy''s negative code, 8 and 16 fail; 0, 1, 3 and 7 do not' {
        foreach ($name in 'Invoke-RobocopyChecked', 'Write-Step', 'Write-Ok', 'Write-Plan', 'Write-Fail') {
            $fn = $script:RobocopyAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        function robocopy { $global:LASTEXITCODE = $script:InstallerRobocopyExit }
        $PlanOnly = $false
        $null = $PlanOnly
        foreach ($exit in -1073741819, 8, 16) {
            $script:InstallerRobocopyExit = $exit
            { Invoke-RobocopyChecked -Arguments @('source', 'destination') -Description 'Deploy application files' 6>$null } |
                Should -Throw -ExpectedMessage "robocopy failed with exit code $exit during: Deploy application files"
        }
        foreach ($exit in 0, 1, 3, 7) {
            $script:InstallerRobocopyExit = $exit
            { Invoke-RobocopyChecked -Arguments @('source', 'destination') -Description 'Deploy application files' 6>$null } |
                Should -Not -Throw -Because "exit $exit is a robocopy success"
        }
    }
}

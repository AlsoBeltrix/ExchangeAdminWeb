#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.5' }

<#
Go-item 15 (.agents/decisions.md 2026-11-13; source .agents/review/archive/findings/sweep-g-38.md):
deploy.ps1's upgrade keeps the binaries its mirror is about to replace and puts them back when the
mirror fails.

Nothing here runs deploy.ps1. Its functions and the upgrade branch's mirror region are lifted from
the script by AST, as DeployInvariants.Tests.ps1 does, and run against folders under TestDrive: only.
robocopy is stood in for by a function where a failure is needed; otherwise that function hands the
call to the real robocopy.exe, which then copies between TestDrive: folders only. The pool start and
the manifest writer are stubs.
#>

BeforeAll {
    $RepoRoot = (Resolve-Path -Path (Join-Path -Path $PSScriptRoot -ChildPath '..\..')).Path
    $script:DeployPath = Join-Path $RepoRoot 'deploy.ps1'
    $script:DeployAst = [System.Management.Automation.Language.Parser]::ParseFile($script:DeployPath, [ref]$null, [ref]$null)
    $script:RealRobocopy = (Get-Command robocopy.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source

    function Get-DeployFunctionText {
        param([string]$Name)
        $fn = $script:DeployAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $Name }, $true)
        if ($null -eq $fn) { throw "deploy.ps1 defines no function $Name" }
        $fn.Extent.Text
    }

    function Get-UpgradeBranch {
        $modeIf = @($script:DeployAst.FindAll({ param($n)
                    $n -is [System.Management.Automation.Language.IfStatementAst] -and
                    $n.Clauses[0].Item1.Extent.Text -eq '$isUpgrade' -and
                    -not ($n.Parent -is [System.Management.Automation.Language.AssignmentStatementAst]) }, $true))
        if ($modeIf.Count -ne 1) { throw "expected one 'if (`$isUpgrade)' mode branch, found $($modeIf.Count)" }
        $modeIf[0]
    }

    # A tree's files as "relative path = SHA256", sorted: two folders with the same string hold the same files.
    function Get-TreeFingerprint {
        param([string]$Root)
        if (-not (Test-Path -LiteralPath $Root)) { return '<absent>' }
        $rootFull = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\')
        @(Get-ChildItem -LiteralPath $rootFull -Recurse -File | ForEach-Object {
                $rel = $_.FullName.Substring($rootFull.Length + 1)
                "$rel=$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)"
            } | Sort-Object) -join "`n"
    }

    function Build-SiteFixture {
        # A site folder holding the previous build's binaries and the runtime state no deploy may touch,
        # and a staging folder holding the new build.
        param([string]$Root)
        $site = Join-Path $Root 'site'
        $staging = Join-Path $Root 'site.staging.20261202000000'
        foreach ($dir in "$site\wwwroot\css", "$site\runtimes\win", "$site\config", "$site\logs", "$staging\wwwroot\css", "$staging\runtimes\win") {
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
        }
        Set-Content -LiteralPath "$site\ExchangeAdminWeb.dll" -Value 'old build main' -Encoding ascii
        Set-Content -LiteralPath "$site\old-only.dll" -Value 'a file only the old build has' -Encoding ascii
        Set-Content -LiteralPath "$site\wwwroot\css\app.css" -Value 'old css' -Encoding ascii
        Set-Content -LiteralPath "$site\runtimes\win\native.dll" -Value 'old native' -Encoding ascii
        Set-Content -LiteralPath "$site\web.config" -Value '<configuration />' -Encoding ascii
        # Runtime state: never copied into the backup, never touched by the mirror or the rollback.
        Set-Content -LiteralPath "$site\appsettings.json" -Value '{ "AllowedHosts": "*", "Security": { "AdminGroups": [ "G" ] } }' -Encoding ascii
        Set-Content -LiteralPath "$site\appsettings.Production.json" -Value '{ "Env": "x" }' -Encoding ascii
        Set-Content -LiteralPath "$site\config\exchangeadmin.db" -Value 'live database' -Encoding ascii
        Set-Content -LiteralPath "$site\config\protected-principals.json" -Value '{}' -Encoding ascii
        Set-Content -LiteralPath "$site\logs\app.log" -Value 'log line' -Encoding ascii

        Set-Content -LiteralPath "$staging\ExchangeAdminWeb.dll" -Value 'new build main' -Encoding ascii
        Set-Content -LiteralPath "$staging\new-only.dll" -Value 'a file only the new build has' -Encoding ascii
        Set-Content -LiteralPath "$staging\wwwroot\css\app.css" -Value 'new css' -Encoding ascii
        Set-Content -LiteralPath "$staging\runtimes\win\native.dll" -Value 'new native' -Encoding ascii
        Set-Content -LiteralPath "$staging\web.config" -Value '<configuration />' -Encoding ascii
        Set-Content -LiteralPath "$staging\appsettings.json" -Value '{ "published": "with real values" }' -Encoding ascii
        # A new build's files carry its own build time. robocopy compares size and time, so two builds'
        # files of one size written in the same second would read to it as the same file.
        $built = (Get-Date).ToUniversalTime().AddHours(1)
        Get-ChildItem -LiteralPath $staging -Recurse -File | ForEach-Object { $_.LastWriteTimeUtc = $built }
        [pscustomobject]@{ Site = $site; Staging = $staging; Root = $Root }
    }

    function Get-RuntimeStateFingerprint {
        param([string]$Site)
        @(
            (Get-TreeFingerprint "$Site\config"),
            (Get-TreeFingerprint "$Site\logs"),
            (Get-FileHash -LiteralPath "$Site\appsettings.json").Hash,
            (Get-FileHash -LiteralPath "$Site\appsettings.Production.json").Hash
        ) -join '|'
    }

    function Get-BinaryFingerprint {
        # The site's files outside config\, logs\ and appsettings*.json.
        param([string]$Root)
        @((Get-TreeFingerprint $Root) -split "`n" | Where-Object { $_ -notmatch '^(config|logs)\\' -and $_ -notmatch '^appsettings[^\\]*\.json=' }) -join "`n"
    }

    foreach ($name in 'Write-Step', 'Write-Success', 'Write-Warn', 'Write-Fail', 'Get-PlatformTokenUrlNotAppliedWarning',
        'Get-BuildBackupPath', 'Backup-PublishedBuild', 'Restore-PublishedBuild', 'Remove-OlderBuildBackup') {
        . ([scriptblock]::Create((Get-DeployFunctionText $name)))
    }
}

Describe 'deploy.ps1 upgrade: binaries backup and rollback (go-item 15)' {

    BeforeEach {
        # Each case gets its own folders under TestDrive: and the real robocopy.exe by default.
        $script:Case = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $script:Case -Force | Out-Null
        $script:RobocopyCalls = New-Object System.Collections.Generic.List[string]
        $script:RobocopyBehaviour = { param([object[]]$Arguments) & $script:RealRobocopy @Arguments | Out-Null }
        function robocopy {
            $script:RobocopyCalls.Add("$($args[0]) -> $($args[1])")
            & $script:RobocopyBehaviour $args
        }
    }

    Context 'Get-BuildBackupPath' {
        It 'names a sibling of the site folder, never a folder inside it' {
            Get-BuildBackupPath -PublishPath 'X:\sites\App' -Timestamp '20261202101500' | Should -BeExactly 'X:\sites\App.binaries.20261202101500'
            Get-BuildBackupPath -PublishPath 'X:\sites\App\' -Timestamp '20261202101500' | Should -BeExactly 'X:\sites\App.binaries.20261202101500' -Because 'a trailing separator must not put the backup inside the folder the mirror purges'
        }
    }

    Context 'Backup-PublishedBuild' {
        It 'copies the binaries and none of appsettings*.json, config\ or logs\, and leaves the site unchanged' {
            $f = Build-SiteFixture $script:Case
            $before = Get-TreeFingerprint $f.Site
            $backup = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261202000001'

            Backup-PublishedBuild -PublishPath $f.Site -BackupPath $backup 6>$null

            Get-TreeFingerprint $backup | Should -BeExactly (Get-BinaryFingerprint $f.Site) -Because 'the backup holds exactly the binaries'
            Test-Path -LiteralPath "$backup\config" | Should -BeFalse
            Test-Path -LiteralPath "$backup\logs" | Should -BeFalse
            @(Get-ChildItem -LiteralPath $backup -Filter 'appsettings*.json' -File).Count | Should -Be 0
            Get-TreeFingerprint $f.Site | Should -BeExactly $before
        }

        It 'stops before the mirror when the copy fails, with the site unchanged and the incomplete copy removed' {
            $f = Build-SiteFixture $script:Case
            $before = Get-TreeFingerprint $f.Site
            $backup = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261202000002'
            # Part of the copy is made, then robocopy reports a failure (a full disk, a locked file).
            $script:RobocopyBehaviour = { param([object[]]$Arguments)
                New-Item -ItemType Directory -Path $Arguments[1] -Force | Out-Null
                Set-Content -LiteralPath (Join-Path $Arguments[1] 'ExchangeAdminWeb.dll') -Value 'partial' -Encoding ascii
                $global:LASTEXITCODE = 8
            }

            $thrown = $null
            try { Backup-PublishedBuild -PublishPath $f.Site -BackupPath $backup 6>$null } catch { $thrown = $_.Exception.Message }

            $thrown | Should -Not -BeNullOrEmpty -Because 'a backup that fails stops the deploy'
            $thrown | Should -BeLike "*could not be backed up to $backup (robocopy exit code 8)*"
            $thrown | Should -BeLike "*stops before the mirror: nothing in $($f.Site) has changed and the app pool has not been stopped*"
            Test-Path -LiteralPath $backup | Should -BeFalse -Because 'an incomplete copy is not left looking like a backup'
            Get-TreeFingerprint $f.Site | Should -BeExactly $before
        }

        It 'refuses a backup folder that already exists, copying nothing' {
            $f = Build-SiteFixture $script:Case
            $backup = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261202000003'
            New-Item -ItemType Directory -Path $backup -Force | Out-Null
            Set-Content -LiteralPath "$backup\someone-elses.txt" -Value 'keep' -Encoding ascii

            { Backup-PublishedBuild -PublishPath $f.Site -BackupPath $backup 6>$null } | Should -Throw "*already exists*nothing in $($f.Site) has changed*"
            $script:RobocopyCalls.Count | Should -Be 0
            Get-Content -LiteralPath "$backup\someone-elses.txt" | Should -BeExactly 'keep'
        }
    }

    Context 'the upgrade branch''s real mirror region, lifted by AST' {
        BeforeAll {
            $statements = @((Get-UpgradeBranch).Clauses[0].Item2.Statements)
            $from = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -eq '$mirrorStarted = $false') { $i } })
            $to = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like 'Remove-OlderBuildBackup *') { $i } })
            if ($from.Count -ne 1 -or $to.Count -ne 1 -or $to[0] -le $from[0]) { throw "the upgrade's mirror region was not found (from $($from -join ','), to $($to -join ','))" }
            $script:MirrorRegion = ($statements[$from[0]..$to[0]] | ForEach-Object { $_.Extent.Text }) -join "`n"

            $script:RunRegion = {
                param($Fixture, [string]$BuildBackup)
                $script:Events = New-Object System.Collections.Generic.List[string]
                ${function:Start-AppPoolWithRetry} = { param($Name) $null = $Name; $script:Events.Add('start') }
                ${function:Write-DeploymentManifest} = { param($PublishFolder, $RepoRoot) $null = $PublishFolder, $RepoRoot; $script:Events.Add('manifest') }
                # Read only by the lifted region.
                Set-Variable -Name StagingPath -Value $Fixture.Staging
                Set-Variable -Name PublishPath -Value $Fixture.Site
                Set-Variable -Name ProjectRoot -Value (Join-Path $Fixture.Root 'source')
                Set-Variable -Name AppPoolName -Value 'ExamplePool'
                Set-Variable -Name configPath -Value (Join-Path $Fixture.Site 'appsettings.json')
                Set-Variable -Name dbBackup -Value (Join-Path $Fixture.Root 'backup\exchangeadmin.db')
                Set-Variable -Name DelineaPlatformTokenUrl -Value $null
                Set-Variable -Name AdminGroups -Value @()
                Set-Variable -Name buildBackup -Value $BuildBackup
                $ErrorActionPreference = 'Stop'
                $thrown = $null
                try { . ([scriptblock]::Create($script:MirrorRegion)) } catch { $thrown = $_.Exception.Message }
                [pscustomobject]@{ Thrown = $thrown; Events = ($script:Events -join ',') }
            }
        }

        It 'a failed mirror restores the previous binaries, leaves runtime config exactly as it was, and fails' {
            $f = Build-SiteFixture $script:Case
            $backup = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261202000010'
            Backup-PublishedBuild -PublishPath $f.Site -BackupPath $backup 6>$null
            $oldBinaries = Get-BinaryFingerprint $f.Site
            $runtime = Get-RuntimeStateFingerprint $f.Site
            # The mirror gets part-way - new files in, an old one deleted - then fails; the rollback is real.
            $script:RobocopyCalls.Clear()
            $script:RobocopyBehaviour = { param([object[]]$Arguments)
                if ($Arguments[0] -like '*.staging.*') {
                    Copy-Item -LiteralPath (Join-Path $Arguments[0] 'ExchangeAdminWeb.dll') -Destination $Arguments[1] -Force
                    Copy-Item -LiteralPath (Join-Path $Arguments[0] 'new-only.dll') -Destination $Arguments[1] -Force
                    Remove-Item -LiteralPath (Join-Path $Arguments[1] 'old-only.dll') -Force
                    $global:LASTEXITCODE = 8
                    return
                }
                & $script:RealRobocopy @Arguments | Out-Null
            }

            $r = & $script:RunRegion $f $backup 6>$null

            $script:RobocopyCalls -join ';' | Should -BeExactly "$($f.Staging) -> $($f.Site);$backup -> $($f.Site)" -Because 'the mirror, then the rollback from the backup'
            Get-BinaryFingerprint $f.Site | Should -BeExactly $oldBinaries -Because 'the previous build is back, the new build''s files gone'
            Get-RuntimeStateFingerprint $f.Site | Should -BeExactly $runtime -Because 'the rollback leaves appsettings*.json, config\ and logs\ as they were, though the backup has none of them'
            $r.Events | Should -BeExactly '' -Because 'the pool is not started and no manifest is written'
            $r.Thrown | Should -BeLike 'robocopy failed with exit code 8 while mirroring*'
            $r.Thrown | Should -BeLike "*The previous binaries were restored from $backup (robocopy exit code *); appsettings*.json, config\ and logs\ were not touched. This run did NOT deploy*"
            $r.Thrown | Should -BeLike '*App pool ExamplePool was LEFT STOPPED*'
            $r.Thrown | Should -Not -BeLike '*ALSO failed*'
            Test-Path -LiteralPath $f.Staging | Should -BeFalse -Because 'staging is still removed'
            Test-Path -LiteralPath $backup | Should -BeTrue -Because 'the backup is kept after a rollback'
        }

        It 'a restore that also fails says so, names the backup, and never says restored' {
            $f = Build-SiteFixture $script:Case
            $backup = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261202000011'
            Backup-PublishedBuild -PublishPath $f.Site -BackupPath $backup 6>$null
            $script:RobocopyCalls.Clear()
            $script:RobocopyBehaviour = { param([object[]]$Arguments) $null = $Arguments; $global:LASTEXITCODE = 16 }

            $r = & $script:RunRegion $f $backup 6>$null

            $script:RobocopyCalls.Count | Should -Be 2 -Because 'the rollback was attempted'
            $r.Thrown | Should -BeLike 'robocopy failed with exit code 16 while mirroring*'
            $r.Thrown | Should -BeLike '*The restore of the previous binaries ALSO failed (robocopy exit code 16)*'
            $r.Thrown | Should -BeLike "*The previous binaries are in ${backup}: restore them by hand*"
            $r.Thrown | Should -BeLike '*App pool ExamplePool was deliberately LEFT STOPPED*'
            $r.Thrown | Should -Not -BeLike '*were restored*'
            $r.Events | Should -BeExactly ''
        }

        It 'a successful mirror makes no rollback, starts the pool, and keeps only the newest backup' {
            $f = Build-SiteFixture $script:Case
            $backup = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261202000012'
            Backup-PublishedBuild -PublishPath $f.Site -BackupPath $backup 6>$null
            $older = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261101000000'
            $unrelated = @((Join-Path $f.Root 'site.binaries.keep-me'), (Join-Path $f.Root 'other.binaries.20261101000000'), (Join-Path $f.Root 'site2.binaries.20261101000000'))
            foreach ($dir in @($older) + $unrelated) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            $runtime = Get-RuntimeStateFingerprint $f.Site
            $script:RobocopyCalls.Clear()

            $r = & $script:RunRegion $f $backup 6>$null

            $r.Thrown | Should -BeNullOrEmpty
            $script:RobocopyCalls -join ';' | Should -BeExactly "$($f.Staging) -> $($f.Site)" -Because 'no rollback after a mirror that succeeded'
            $r.Events | Should -BeExactly 'start,manifest'
            Get-Content -LiteralPath "$($f.Site)\ExchangeAdminWeb.dll" | Should -BeExactly 'new build main'
            Get-RuntimeStateFingerprint $f.Site | Should -BeExactly $runtime
            Test-Path -LiteralPath $backup | Should -BeTrue -Because 'this run''s backup, the build it replaced, is kept'
            Test-Path -LiteralPath $older | Should -BeFalse -Because 'an older backup of the same folder is removed'
            foreach ($dir in $unrelated) { Test-Path -LiteralPath $dir | Should -BeTrue -Because "$dir is not a binaries backup of this folder" }
        }

        It 'a failure after a complete mirror is not rolled back and keeps its own error' {
            $f = Build-SiteFixture $script:Case
            $backup = Get-BuildBackupPath -PublishPath $f.Site -Timestamp '20261202000013'
            Backup-PublishedBuild -PublishPath $f.Site -BackupPath $backup 6>$null
            # The reconciliation reads appsettings.json; a malformed one fails after the mirror.
            Set-Content -LiteralPath "$($f.Site)\appsettings.json" -Value '{ "AllowedHosts": ' -Encoding ascii
            $script:RobocopyCalls.Clear()

            $r = & $script:RunRegion $f $backup 6>$null

            $script:RobocopyCalls.Count | Should -Be 1 -Because 'the new build is whole; nothing is rolled back'
            $r.Thrown | Should -Not -BeNullOrEmpty
            $r.Thrown | Should -Not -BeLike '*restore*'
            $r.Events | Should -BeExactly 'start' -Because 'the complete mirror is started (cdt-16)'
            Get-Content -LiteralPath "$($f.Site)\ExchangeAdminWeb.dll" | Should -BeExactly 'new build main'
        }
    }

    Context 'Remove-OlderBuildBackup' {
        It 'warns, and does not fail the deploy, when an older backup cannot be removed' {
            $site = Join-Path $script:Case 'site'
            New-Item -ItemType Directory -Path $site -Force | Out-Null
            $keep = Get-BuildBackupPath -PublishPath $site -Timestamp '20261202000020'
            $older = Get-BuildBackupPath -PublishPath $site -Timestamp '20261101000000'
            New-Item -ItemType Directory -Path $keep, $older -Force | Out-Null
            $warnings = New-Object System.Collections.Generic.List[string]
            ${function:Write-Warn} = { param($m) $warnings.Add("$m") }
            ${function:Remove-Item} = { throw 'The process cannot access the file because it is being used by another process.' }

            { Remove-OlderBuildBackup -PublishPath $site -KeepPath $keep 6>$null } | Should -Not -Throw
            $warnings -join "`n" | Should -BeLike "*Older binaries backup $older was not removed (The process cannot access the file*"
            Test-Path -LiteralPath $older | Should -BeTrue
            Test-Path -LiteralPath $keep | Should -BeTrue
        }
    }

    Context 'where the steps sit in deploy.ps1 (AST)' {
        It 'backs up in the upgrade branch only, before the stop, outside any try, and the fresh-install branch is unchanged' {
            $modeIf = Get-UpgradeBranch
            $upgrade = @($modeIf.Clauses[0].Item2.Statements)
            $backupAt = @(for ($i = 0; $i -lt $upgrade.Count; $i++) { if ($upgrade[$i].Extent.Text -eq 'Backup-PublishedBuild -PublishPath $PublishPath -BackupPath $buildBackup') { $i } })
            $pathAt = @(for ($i = 0; $i -lt $upgrade.Count; $i++) { if ($upgrade[$i].Extent.Text -eq '$buildBackup = Get-BuildBackupPath -PublishPath $PublishPath -Timestamp $timestamp') { $i } })
            $stopAt = @(for ($i = 0; $i -lt $upgrade.Count; $i++) { if ($upgrade[$i].Extent.Text -like '$poolState = Stop-AppPoolVerified*') { $i } })
            $backupAt.Count | Should -Be 1 -Because 'a statement of the branch itself, so a failure stops the run'
            $pathAt.Count | Should -Be 1
            $pathAt[0] | Should -BeLessThan $backupAt[0]
            $backupAt[0] | Should -BeLessThan $stopAt[0] -Because 'the backup is taken while the application still runs, so a failed one leaves it running'

            foreach ($name in 'Backup-PublishedBuild', 'Restore-PublishedBuild', 'Remove-OlderBuildBackup') {
                @($modeIf.ElseClause.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq $name }, $true)).Count |
                    Should -Be 0 -Because "the fresh-install branch is not part of go-item 15 ($name)"
            }
        }

        It 'rolls back only from the mirror try''s catch, gated on a mirror that started and did not complete' {
            $upgrade = @((Get-UpgradeBranch).Clauses[0].Item2.Statements)
            $mirrorTry = @($upgrade | Where-Object { $_ -is [System.Management.Automation.Language.TryStatementAst] -and $_.Body.Extent.Text -match '& robocopy @robocopyArgs' })
            $mirrorTry.Count | Should -Be 1
            $mirrorTry[0].CatchClauses.Count | Should -Be 1
            $catch = $mirrorTry[0].CatchClauses[0].Body
            $catch.Statements[0].Extent.Text | Should -BeExactly 'if (-not $mirrorStarted -or $mirrorSucceeded) { throw }' -Because 'any other failure is rethrown unchanged, with nothing rolled back'
            $restores = @($script:DeployAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Restore-PublishedBuild' }, $true))
            $restores.Count | Should -Be 1
            [object]::ReferenceEquals($restores[0].Parent.Parent.Parent, $catch) | Should -BeTrue -Because 'the one rollback is a statement of that catch'

            $body = @($mirrorTry[0].Body.Statements)
            $startedAt = @(for ($i = 0; $i -lt $body.Count; $i++) { if ($body[$i].Extent.Text -eq '$mirrorStarted = $true') { $i } })
            $robocopyAt = @(for ($i = 0; $i -lt $body.Count; $i++) { if ($body[$i].Extent.Text -like '& robocopy*') { $i } })
            $startedAt.Count | Should -Be 1
            $robocopyAt[0] | Should -Be ($startedAt[0] + 1) -Because 'the flag is set immediately before the mirror'
        }
    }
}

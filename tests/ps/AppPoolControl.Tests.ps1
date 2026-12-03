<#
Behavioral tests for tools/AppPoolControl.psm1 (audit finding A35).

The defect was an empty catch around Stop-WebAppPool followed by a fixed sleep, after
which robocopy /MIR replaced the binaries of a possibly-still-running application. These
drive the real function and assert on what it does when IIS does not cooperate.

No IIS is needed: the three IIS operations are injectable script blocks whose defaults are
the real cmdlets. The injection exists for this suite, so the suite uses it.
#>

Set-StrictMode -Version Latest

BeforeAll {
    $script:ModulePath = Join-Path $PSScriptRoot '..\..\tools\AppPoolControl.psm1'
    Import-Module $script:ModulePath -Force
}

AfterAll {
    Remove-Module AppPoolControl -Force -ErrorAction SilentlyContinue
}

Describe 'Stop-AppPoolVerified' {

    Context 'when the pool stops' {

        It 'returns Stopped once IIS reports it stopped' {
            $result = Stop-AppPoolVerified -Name 'Pool' `
                -ExistsProbe { $true } `
                -StopAction  { } `
                -StateProbe  { 'Stopped' } `
                -Sleep       { }

            $result | Should -Be 'Stopped'
        }

        It 'waits for a pool that is still stopping rather than trusting a fixed sleep' {
            # The old code slept 3 seconds and carried on. A pool draining a long request
            # takes longer than any guess, so the function must keep asking.
            $script:states = @('Starting', 'Stopping', 'Stopping', 'Stopped')
            $script:index = 0
            $script:sleeps = 0

            $result = Stop-AppPoolVerified -Name 'Pool' `
                -ExistsProbe { $true } `
                -StopAction  { } `
                -StateProbe  { $s = $script:states[$script:index]; $script:index++; $s } `
                -Sleep       { $script:sleeps++ }

            $result | Should -Be 'Stopped'
            $script:sleeps | Should -Be 3
        }

        It 'tolerates the already-stopped exception, which is why the catch existed' {
            # Stop-WebAppPool throws on an already-stopped pool. That must stay harmless -
            # a fix that propagated it would break every redeploy of a stopped instance.
            $result = Stop-AppPoolVerified -Name 'Pool' `
                -ExistsProbe { $true } `
                -StopAction  { throw 'The application pool is already stopped.' } `
                -StateProbe  { 'Stopped' } `
                -Sleep       { }

            $result | Should -Be 'Stopped'
        }
    }

    Context 'when the pool does not stop' {

        It 'throws rather than letting the caller deploy over a running application' {
            # THE FINDING. Previously this swallowed and continued into robocopy /MIR.
            {
                Stop-AppPoolVerified -Name 'Pool' -TimeoutSeconds 0 `
                    -ExistsProbe { $true } `
                    -StopAction  { throw 'Access denied.' } `
                    -StateProbe  { 'Started' } `
                    -Sleep       { }
            } | Should -Throw -ExpectedMessage "*still 'Started'*"
        }

        It 'surfaces what the stop attempt said, because the cause changes the fix' {
            # "Access denied" is a different problem from a worker that will not exit, and
            # the old empty catch threw that distinction away.
            {
                Stop-AppPoolVerified -Name 'Pool' -TimeoutSeconds 0 `
                    -ExistsProbe { $true } `
                    -StopAction  { throw 'Access denied.' } `
                    -StateProbe  { 'Started' } `
                    -Sleep       { }
            } | Should -Throw -ExpectedMessage '*stop attempt reported: Access denied.*'
        }

        It 'names the pool and refuses in terms the operator can act on' {
            {
                Stop-AppPoolVerified -Name 'ExchangeAdminWeb' -TimeoutSeconds 0 `
                    -ExistsProbe { $true } `
                    -StopAction  { } `
                    -StateProbe  { 'Stopping' } `
                    -Sleep       { }
            } | Should -Throw -ExpectedMessage '*ExchangeAdminWeb*Refusing to deploy over a running application*'
        }

        It 'fails closed when the state cannot be read at all' {
            # An unreadable state is not a stopped pool.
            {
                Stop-AppPoolVerified -Name 'Pool' `
                    -ExistsProbe { $true } `
                    -StopAction  { } `
                    -StateProbe  { throw 'RPC server unavailable' } `
                    -Sleep       { }
            } | Should -Throw -ExpectedMessage '*cannot be confirmed stopped*'
        }
    }

    Context 'when there is no such pool' {

        It 'reports Absent instead of throwing, because nothing is serving' {
            # The installer's first run. There is no live application to corrupt.
            $script:stopCalled = $false

            $result = Stop-AppPoolVerified -Name 'Pool' `
                -ExistsProbe { $false } `
                -StopAction  { $script:stopCalled = $true } `
                -StateProbe  { 'Started' } `
                -Sleep       { }

            $result | Should -Be 'Absent'
            $script:stopCalled | Should -BeFalse
        }
    }
}

Describe 'A35 call sites' {

    It 'leaves no bare Stop-WebAppPool before a mirroring deploy' {
        # The guard that would catch a new copy of the old pattern being pasted back in.
        $repo = Join-Path $PSScriptRoot '..\..'
        foreach ($file in @('deploy.ps1', 'tools\Install-ExchangeAdminWeb.ps1')) {
            $text = Get-Content (Join-Path $repo $file) -Raw
            $text | Should -Not -Match 'try \{ Stop-WebAppPool[^}]*\} catch \{\}'
        }

        # aud-a38b: the promotion's copy had a different shape - no empty catch, just a bare
        # call and a fixed sleep - so the pattern above could never have caught it.
        $promote = Get-Content (Join-Path $repo 'tools\promote-dev-to-prod.ps1') -Raw
        $promote | Should -Not -Match '(?m)^\s*Stop-WebAppPool\b'
    }

    It 'calls the verified stop in both deploy paths and in the installer' {
        $repo = Join-Path $PSScriptRoot '..\..'

        $deploy = Get-Content (Join-Path $repo 'deploy.ps1') -Raw
        ([regex]::Matches($deploy, 'Stop-AppPoolVerified')).Count | Should -Be 2

        $install = Get-Content (Join-Path $repo 'tools\Install-ExchangeAdminWeb.ps1') -Raw
        ([regex]::Matches($install, 'Stop-AppPoolVerified')).Count | Should -Be 1
    }

    It 'keeps the module pure ASCII, because Windows PowerShell 5.1 reads deploy.ps1' {
        # Architectural Invariant 6: a BOM-less file with non-ASCII is read as ANSI by 5.1
        # and becomes a parse error. deploy.ps1 imports this module.
        $bytes = [System.IO.File]::ReadAllBytes((Join-Path $PSScriptRoot '..\..\tools\AppPoolControl.psm1'))
        ($bytes | Where-Object { $_ -gt 127 }).Count | Should -Be 0
    }
}

Describe 'Resolve-AppPoolIdentityPlan' {

    # Audit finding A34. The installer treated an omitted -ServiceAccount as an instruction
    # to set identityType 4, so an UPDATE silently moved a pool off its domain service
    # account - taking the credential store, the certificate private key, the directory and
    # the shared config database with it, none of which failed at install time.

    Context 'an update that does not mention the service account' {

        It 'keeps an existing custom identity instead of resetting it' {
            $plan = Resolve-AppPoolIdentityPlan -AppPoolName 'ExchangeAdminWeb' `
                -PoolExists $true -ExistingIdentityType 3 -ExistingUserName 'CONTOSO\svc-eaw' `
                -ResetRequested $false

            $plan.Action | Should -Be 'PreserveExisting'
        }

        It 'ACLs the account the app actually runs as, not the virtual account' {
            # Preserving the identity and then granting Modify to "IIS AppPool\<name>" would
            # be the same outage by a longer route.
            $plan = Resolve-AppPoolIdentityPlan -AppPoolName 'ExchangeAdminWeb' `
                -PoolExists $true -ExistingIdentityType 3 -ExistingUserName 'CONTOSO\svc-eaw' `
                -ResetRequested $false

            $plan.IdentityForAcl | Should -Be 'CONTOSO\svc-eaw'
        }

        It 'tells the operator how to change it on purpose' {
            $plan = Resolve-AppPoolIdentityPlan -AppPoolName 'ExchangeAdminWeb' `
                -PoolExists $true -ExistingIdentityType 3 -ExistingUserName 'CONTOSO\svc-eaw' `
                -ResetRequested $false

            $plan.Reason | Should -Match '-ServiceAccount'
            $plan.Reason | Should -Match '-ResetAppPoolIdentity'
        }
    }

    Context 'a pool already on ApplicationPoolIdentity' {

        It 'sets ApplicationPoolIdentity without comment' {
            # Nothing is being taken away, so there is nothing to warn about.
            $plan = Resolve-AppPoolIdentityPlan -AppPoolName 'ExchangeAdminWeb' `
                -PoolExists $true -ExistingIdentityType 4 -ExistingUserName '' `
                -ResetRequested $false

            $plan.Action | Should -Be 'SetApplicationPoolIdentity'
            $plan.IdentityForAcl | Should -Be 'IIS AppPool\ExchangeAdminWeb'
            $plan.Reason | Should -BeNullOrEmpty
        }
    }

    Context 'a fresh install' {

        It 'defaults to ApplicationPoolIdentity when no account is given' {
            $plan = Resolve-AppPoolIdentityPlan -AppPoolName 'ExchangeAdminWeb' `
                -PoolExists $false -ExistingIdentityType $null -ExistingUserName '' `
                -ResetRequested $false

            $plan.Action | Should -Be 'SetApplicationPoolIdentity'
            $plan.IdentityForAcl | Should -Be 'IIS AppPool\ExchangeAdminWeb'
        }

        It 'uses the named account when one is given' {
            $plan = Resolve-AppPoolIdentityPlan -ServiceAccount 'CONTOSO\svc-eaw' `
                -AppPoolName 'ExchangeAdminWeb' -PoolExists $false `
                -ExistingIdentityType $null -ExistingUserName '' -ResetRequested $false

            $plan.Action | Should -Be 'SetCustom'
            $plan.IdentityForAcl | Should -Be 'CONTOSO\svc-eaw'
        }
    }

    Context 'changing the identity on purpose' {

        It 'switches to a different named account' {
            $plan = Resolve-AppPoolIdentityPlan -ServiceAccount 'CONTOSO\svc-new' `
                -AppPoolName 'ExchangeAdminWeb' -PoolExists $true `
                -ExistingIdentityType 3 -ExistingUserName 'CONTOSO\svc-old' -ResetRequested $false

            $plan.Action | Should -Be 'SetCustom'
            $plan.IdentityForAcl | Should -Be 'CONTOSO\svc-new'
        }

        It 'resets to ApplicationPoolIdentity when explicitly asked, and says what breaks' {
            $plan = Resolve-AppPoolIdentityPlan -AppPoolName 'ExchangeAdminWeb' `
                -PoolExists $true -ExistingIdentityType 3 -ExistingUserName 'CONTOSO\svc-eaw' `
                -ResetRequested $true

            $plan.Action | Should -Be 'SetApplicationPoolIdentity'
            $plan.IdentityForAcl | Should -Be 'IIS AppPool\ExchangeAdminWeb'
            $plan.Reason | Should -Match 'CONTOSO\\svc-eaw'
            $plan.Reason | Should -Match 'credential store'
        }
    }
}

Describe 'A34 call site' {

    It 'acts on the decision, not on whether -ServiceAccount was passed' {
        $installer = Get-Content (Join-Path $PSScriptRoot '..\..\tools\Install-ExchangeAdminWeb.ps1') -Raw

        $installer | Should -Match "identityPlan.Action -eq 'SetCustom'"
        $installer | Should -Match "identityPlan.Action -eq 'SetApplicationPoolIdentity'"

        # The old unconditional else is what reset the identity.
        $installer | Should -Not -Match '\} else \{\s*Set-ItemProperty[^\n]*identityType -Value 4'
    }

    It 'grants the folder ACLs to the identity the plan chose' {
        $installer = Get-Content (Join-Path $PSScriptRoot '..\..\tools\Install-ExchangeAdminWeb.ps1') -Raw

        $installer | Should -Match '\$appPoolIdentity = \$identityPlan.IdentityForAcl'
    }

    It 'offers the reset as an explicit switch' {
        $installer = Get-Content (Join-Path $PSScriptRoot '..\..\tools\Install-ExchangeAdminWeb.ps1') -Raw

        $installer | Should -Match '\[switch\]\$ResetAppPoolIdentity'
    }
}

Describe 'cdt-62: the pool identity is read as text' {

    # Finding cdt-62. The installer cast processModel.identityType with [int]. The provider reports
    # the NAME under PowerShell 7 and the number under Windows PowerShell 5.1, and the 2026-09-08
    # cutover failed on exactly that cast: "Cannot convert value SpecificUser to type System.Int32"
    # (7ba6b255). deploy.ps1 and the cutover script match the text; the installer now does too.

    Context 'ConvertTo-AppPoolIdentityType' {

        It 'maps <Reported> to <Expected>' -TestCases @(
            @{ Reported = 'SpecificUser'; Expected = 3 }
            @{ Reported = 3; Expected = 3 }
            @{ Reported = '3'; Expected = 3 }
            @{ Reported = 'ApplicationPoolIdentity'; Expected = 4 }
            @{ Reported = 4; Expected = 4 }
            @{ Reported = 'LocalSystem'; Expected = 0 }
            @{ Reported = 0; Expected = 0 }
            @{ Reported = 'LocalService'; Expected = 1 }
            @{ Reported = 'NetworkService'; Expected = 2 }
            @{ Reported = 2; Expected = 2 }
        ) {
            ConvertTo-AppPoolIdentityType -IdentityType $Reported -AppPoolName 'ExchangeAdminWeb' | Should -Be $Expected
        }

        It 'refuses <Reported>, naming it, rather than reading it as no custom identity' -TestCases @(
            @{ Reported = 'SomethingNew' }
            @{ Reported = 7 }
            @{ Reported = '' }
            @{ Reported = $null }
        ) {
            # Read as "not a custom identity", an unplaced value would move the pool to
            # ApplicationPoolIdentity - audit finding A34 by another road.
            { ConvertTo-AppPoolIdentityType -IdentityType $Reported -AppPoolName 'ExchangeAdminWeb' } |
                Should -Throw -ExpectedMessage "*identityType '$Reported'*ExchangeAdminWeb*Nothing was changed*"
        }
    }

    Context 'the installer''s own read of an existing pool' {

        BeforeAll {
            # The installer's own statement, lifted from its source by the parser and run unchanged,
            # with a stand-in Get-ItemProperty answering the pool's processModel. Nothing else of the
            # installer runs and no IIS is touched.
            $installerPath = (Resolve-Path (Join-Path $PSScriptRoot '..\..\tools\Install-ExchangeAdminWeb.ps1')).Path
            $tokens = $null
            $parseErrors = $null
            $installerAst = [System.Management.Automation.Language.Parser]::ParseFile($installerPath, [ref]$tokens, [ref]$parseErrors)
            $reads = @($installerAst.FindAll({
                        param($node)
                        $node -is [System.Management.Automation.Language.IfStatementAst] -and
                        $node.Clauses[0].Item1.Extent.Text -eq '$poolExists' -and
                        $node.Clauses[0].Item2.Extent.Text -match 'Get-ItemProperty[^\r\n]*-Name processModel'
                    }, $true))
            $script:IdentityReadCount = $reads.Count
            $script:IdentityRead = [scriptblock]::Create($reads[0].Extent.Text)

            function Invoke-InstallerIdentityRead {
                [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'Reported',
                    Justification = 'Read by the stand-in Get-ItemProperty below, through the caller scope')]
                param($Reported)
                $poolExists = $true
                $AppPoolName = 'ExchangeAdminWeb'
                $existingIdentityType = $null
                $existingUser = $null
                function Get-ItemProperty {
                    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '',
                        Justification = 'The installer passes both; the stand-in answers whatever it is asked')]
                    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidOverwritingBuiltInCmdlets', '',
                        Justification = 'A stand-in for the IIS read, scoped to this helper, so no test reaches IIS')]
                    param([string]$Path, [string]$Name)
                    [pscustomobject]@{ identityType = $Reported; userName = 'CONTOSO\svc-eaw' }
                }
                . $script:IdentityRead
                [pscustomobject]@{ IdentityType = $existingIdentityType; UserName = $existingUser; PoolExists = $poolExists; Pool = $AppPoolName }
            }
        }

        It 'finds the one read of the existing pool in the installer' {
            $script:IdentityReadCount | Should -Be 1
        }

        It 'reads a pool reported as <Reported> as a specific user, and the plan keeps that account' -TestCases @(
            @{ Reported = 'SpecificUser' }
            @{ Reported = 3 }
        ) {
            $read = Invoke-InstallerIdentityRead $Reported

            $read.IdentityType | Should -Be 3
            $read.UserName | Should -Be 'CONTOSO\svc-eaw'
            $plan = Resolve-AppPoolIdentityPlan -AppPoolName $read.Pool -PoolExists $read.PoolExists `
                -ExistingIdentityType $read.IdentityType -ExistingUserName $read.UserName -ResetRequested $false
            $plan.Action | Should -Be 'PreserveExisting'
            $plan.IdentityForAcl | Should -Be 'CONTOSO\svc-eaw'
        }

        It 'reads a pool reported as <Reported> as ApplicationPoolIdentity' -TestCases @(
            @{ Reported = 'ApplicationPoolIdentity' }
            @{ Reported = 4 }
        ) {
            (Invoke-InstallerIdentityRead $Reported).IdentityType | Should -Be 4
        }

        It 'refuses an identityType it cannot place, before anything is changed' {
            { Invoke-InstallerIdentityRead 'SomethingNew' } | Should -Throw -ExpectedMessage '*Nothing was changed*'
        }
    }
}

Describe 'Start-AppPoolVerified' {

    # Audit finding A38. The promotion script called Start-WebAppPool and printed "Prod app
    # pool started" on the next line, having checked nothing.

    It 'returns Started once IIS confirms it' {
        $result = Start-AppPoolVerified -Name 'Pool' `
            -ExistsProbe { $true } -StartAction { } -StateProbe { 'Started' } -Sleep { }

        $result | Should -Be 'Started'
    }

    It 'waits through Starting rather than reporting the request as the outcome' {
        $script:states = @('Stopped', 'Starting', 'Started')
        $script:index = 0

        $result = Start-AppPoolVerified -Name 'Pool' `
            -ExistsProbe { $true } -StartAction { } `
            -StateProbe { $s = $script:states[$script:index]; $script:index++; $s } -Sleep { }

        $result | Should -Be 'Started'
    }

    It 'throws when the pool never reaches Started, and says the application is down' {
        # THE FINDING. IIS accepts the request; the pool stays stopped; the operator was
        # told it was running.
        {
            Start-AppPoolVerified -Name 'ExchangeAdminWeb' -TimeoutSeconds 0 `
                -ExistsProbe { $true } -StartAction { } -StateProbe { 'Stopped' } -Sleep { }
        } | Should -Throw -ExpectedMessage '*ExchangeAdminWeb*DOWN*'
    }

    It 'surfaces what the start attempt said' {
        {
            Start-AppPoolVerified -Name 'Pool' -TimeoutSeconds 0 `
                -ExistsProbe { $true } `
                -StartAction { throw 'The service cannot be started.' } `
                -StateProbe { 'Stopped' } -Sleep { }
        } | Should -Throw -ExpectedMessage '*start attempt reported: The service cannot be started.*'
    }

    It 'treats a missing pool as an error, unlike the stop side' {
        # Asymmetry on purpose: nothing to stop is safe, nothing to start means the
        # application that was supposed to come back is not there.
        {
            Start-AppPoolVerified -Name 'Pool' `
                -ExistsProbe { $false } -StartAction { } -StateProbe { 'Started' } -Sleep { }
        } | Should -Throw -ExpectedMessage '*does not exist*'
    }

    It 'fails closed when the state cannot be read' {
        {
            Start-AppPoolVerified -Name 'Pool' `
                -ExistsProbe { $true } -StartAction { } `
                -StateProbe { throw 'RPC server unavailable' } -Sleep { }
        } | Should -Throw -ExpectedMessage '*cannot be confirmed running*'
    }
}

Describe 'A38: the promotion restart cannot erase the promotion verdict' {

    BeforeAll {
        $script:Promote = Get-Content (Join-Path $PSScriptRoot '..\..\tools\promote-dev-to-prod.ps1') -Raw
    }

    It 'does not let the restart throw out of the finally block' {
        # An exception raised in finally REPLACES whatever was propagating, so a failed
        # restart used to erase the promotion and rollback verdict entirely.
        # On a real run the start is gated only on a stop having been asked for, inside the try.
        $script:Promote | Should -Match '(?s)\} finally \{.*?try \{\s*if \(-not \$Apply -or \$script:prodStopRequested\) \{\s*Start-AppPoolChecked'
    }

    It 'records the restart failure instead of discarding it' {
        $script:Promote | Should -Match '\$poolStartError = \$_.Exception.Message'
    }

    It 'reports a failed promotion AND a dead pool together, not whichever threw last' {
        $script:Promote | Should -Match '(?s)if \(\$promotionFailed\).*?if \(\$poolStartOutcome -eq ''Failed''\).*?NOT running'
    }

    It 'reports the case the old shape could not: promotion succeeded, application down' {
        # New binaries in place, pool stopped, and previously a success message.
        #
        # The condition and the throw are matched TOGETHER. A first version of this guard
        # asserted only the message text, and a mutation that changed the branch to
        # if ($false) left the string sitting there unreachable and the guard green - the
        # repo's recurring "a source scan passes for the wrong reason" trap.
        $script:Promote | Should -Match '(?s)if \(\$poolStartOutcome -eq ''Failed''\) \{\s*throw "Promotion completed and prod now holds the new binaries, but the app pool did not start'
        $script:Promote | Should -Match '(?s)if \(\$poolStartOutcome -eq ''Unknown''\) \{\s*throw "Promotion completed and prod now holds the new binaries, but the app pool''s start could not be confirmed'
    }

    It 'confirms the pool is running rather than announcing it' {
        $script:Promote | Should -Match 'Start-AppPoolVerified -Name \$Name'
        $script:Promote | Should -Not -Match '(?m)^\s*Start-WebAppPool -Name \$Name\s*$'
    }
}

Describe 'aud-a38b: the promotion confirms its pool stopped before mirroring over it' {

    # The promotion stopped prod with a bare Stop-WebAppPool and a three-second sleep, then
    # mirrored dev over the live prod folder. aud-a35 replaced that pattern in deploy.ps1 and
    # the installer, and aud-a38 replaced the START half of this script. These pin the STOP half.

    BeforeAll {
        $promotePath = (Resolve-Path (Join-Path $PSScriptRoot '..\..\tools\promote-dev-to-prod.ps1')).Path
        $tokens = $null
        $parseErrors = $null
        $script:PromoteAst = [System.Management.Automation.Language.Parser]::ParseFile($promotePath, [ref]$tokens, [ref]$parseErrors)
        $script:PromoteText = Get-Content -LiteralPath $promotePath -Raw

        function Get-PromoteFunction {
            param([string]$FunctionName)
            $script:PromoteAst.FindAll({
                    param($node)
                    $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
                }, $true) | Where-Object Name -EQ $FunctionName | Select-Object -First 1
        }

        function Get-PromoteCommand {
            param([string]$CommandName)
            @($script:PromoteAst.FindAll({
                        param($node)
                        $node -is [System.Management.Automation.Language.CommandAst]
                    }, $true) | Where-Object { $_.GetCommandName() -eq $CommandName })
        }

        # The script runs its promotion at the top level, so it cannot be dot-sourced. Its stop
        # step, and the helpers that step calls, are lifted out of the file unchanged and
        # defined here, so the tests below drive the code that ships.
        foreach ($name in 'Write-Step', 'Write-Ok', 'Write-Warn', 'Write-Fail', 'Write-AppPoolSharingReport', 'Stop-AppPoolChecked') {
            . ([scriptblock]::Create((Get-PromoteFunction $name).Extent.Text))
        }

        # Stand-ins, each recording what it was asked to do. Stop-WebAppPool is among them so
        # that no run of this suite - a mutation that pastes the bare call back included - can
        # reach the real IIS cmdlet on a machine that has IIS.
        $script:promoteEvents = [System.Collections.Generic.List[string]]::new()
        function Write-Plan { param([string]$Message) $script:promoteEvents.Add("plan: $Message") }
        function Assert-NoActiveBulkJobsBeforeRecycle {
            param([string]$ConfigDir, [string]$AppPath, [switch]$PlanOnly)
            $script:promoteEvents.Add("jobs: $ConfigDir $AppPath PlanOnly=$([bool]$PlanOnly)")
            # An active job: the check warns, and must not stop the promotion.
            [pscustomobject]@{ JobId = 'job-1'; Status = 'Running' }
        }
        function Stop-WebAppPool { param([string]$Name) $script:promoteEvents.Add("bare Stop-WebAppPool: $Name") }

        # The module's own injection points, reached through the real Stop-AppPoolVerified that
        # the lifted stop step calls. $PSDefaultParameterValues is read from the caller's scope,
        # so each test sets it locally and nothing leaks between tests.
        #
        # A script block VALUE in $PSDefaultParameterValues is evaluated to produce the default,
        # so each probe is handed over wrapped in a block that returns it. The first draft passed
        # the probes bare: the binding failed with only a warning, the real IIS probe ran instead,
        # and two of the tests below still passed. Each test therefore also proves that its own
        # probe was the one consulted.
        function New-PoolProbe {
            [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '',
                Justification = 'Exists, State, Serving and Others are used inside GetNewClosure blocks; the analyzer cannot see into them')]
            param(
                [scriptblock]$Exists,
                [scriptblock]$State,
                [int]$TimeoutSeconds = 60,
                # aud-a38c: what IIS reports serving the prod folder. By default, the prod pool alone.
                [scriptblock]$Serving = {
                    $script:promoteEvents.Add('applications probe')
                    [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = 'X:\prod' }
                },
                # cdt-58: what IIS reports to the sharing report before the stop. By default prod alone,
                # which is at the folder and so no OTHER application. Its own event name: the tests
                # above take IndexOf('applications probe') and it must keep meaning the folder check.
                [scriptblock]$Others = {
                    $script:promoteEvents.Add('other-applications probe')
                    [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = 'X:\prod' }
                }
            )
            @{
                'Assert-AppPoolServesPath:ApplicationsProbe' = { $Serving }.GetNewClosure()
                'Get-AppPoolOtherApplication:ApplicationsProbe' = { $Others }.GetNewClosure()
                'Stop-AppPoolVerified:ExistsProbe'    = { $Exists }.GetNewClosure()
                'Stop-AppPoolVerified:StopAction'     = { { param($PoolName) $script:promoteEvents.Add("verified stop: $PoolName") } }
                'Stop-AppPoolVerified:StateProbe'     = { $State }.GetNewClosure()
                'Stop-AppPoolVerified:Sleep'          = { { } }
                'Stop-AppPoolVerified:TimeoutSeconds' = $TimeoutSeconds
            }
        }
    }

    BeforeEach {
        $script:promoteEvents.Clear()
    }

    Context 'the stop step, driven through the module''s injectable probes' {

        It 'stops the pool it was given, through the verified stop, when IIS confirms Stopped' {
            # The lifted functions read the script-level -Apply switch.
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe -Exists { $true } -State { 'Stopped' }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            $script:promoteEvents | Should -Contain 'verified stop: aud-a38b-prod'
            $script:promoteEvents | Should -Not -Contain 'bare Stop-WebAppPool: aud-a38b-prod'
        }

        It 'refuses an absent prod pool, because prod must exist to be promoted to' {
            # Stop-AppPoolVerified reports Absent without throwing - right for a first install,
            # wrong here: a promotion replaces a prod application that must already exist.
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe -Exists { $script:promoteEvents.Add('exists probe'); $false } -State { 'Started' }

            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -PublishPath 'X:\prod' } |
                Should -Throw -ExpectedMessage "*'aud-a38b-prod' does not exist*must exist to be promoted to*"
            $script:promoteEvents | Should -Contain 'exists probe'
        }

        It 'lets a pool that will not stop end the promotion before the mirror' {
            # THE FINDING. The old shape slept three seconds and carried on regardless.
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe -Exists { $true } -State { 'Started' } -TimeoutSeconds 0

            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -PublishPath 'X:\prod' } |
                Should -Throw -ExpectedMessage "*'aud-a38b-prod' is still 'Started'*Refusing to deploy over a running application*"
            $script:promoteEvents | Should -Contain 'verified stop: aud-a38b-prod'
        }

        It 'warns about active bulk jobs before the stop, and does not let them block it' {
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe -Exists { $true } -State { 'Stopped' }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            $jobs = $script:promoteEvents.IndexOf('jobs: X:\prod\config X:\dev PlanOnly=False')
            $stop = $script:promoteEvents.IndexOf('verified stop: aud-a38b-prod')
            $jobs | Should -BeGreaterOrEqual 0
            $stop | Should -BeGreaterThan $jobs
        }

        It 'in a dry run prints the plan and touches no pool' {
            Set-Variable -Name Apply -Value $false
            $PSDefaultParameterValues = New-PoolProbe `
                -Exists { $script:promoteEvents.Add('exists probe'); $true } `
                -State { $script:promoteEvents.Add('state probe'); 'Stopped' }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'state probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
            $script:promoteEvents | Should -Contain 'jobs: X:\prod\config X:\dev PlanOnly=True'
            @($script:promoteEvents | Where-Object { $_ -like 'plan: Stop-AppPoolVerified -Name aud-a38b-prod*' }).Count | Should -Be 1
        }
    }

    Context 'cdt-58: what else the pool serves is named, and its jobs read, before the stop' {

        # The checks before the stop looked only at prod: its jobs, and the IIS nodes at or inside the
        # prod folder. An application the same pool serves from elsewhere went down with it unannounced,
        # and its bulk jobs were never read.

        BeforeAll {
            # A drive letter this host does not have, so that an application IIS still names on it can be
            # listed. Join-Path throws on such a drive (checked in the test that uses it).
            $inUse = @([System.IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1).ToUpperInvariant() })
            $inUse += @(Get-PSDrive -PSProvider FileSystem | ForEach-Object { $_.Name.ToUpperInvariant() })
            $script:Cdt58MissingDrive = @('Q', 'R', 'S', 'T', 'U', 'V', 'W', 'Y', 'Z', 'J', 'K', 'L', 'M', 'N', 'O', 'P' | Where-Object { $inUse -notcontains $_ })[0]
        }

        BeforeEach {
            # Every line the lifted functions print, in order with the stand-ins' events. Defined in the
            # test's own scope, so it goes with the test.
            ${function:Write-Host} = { param([Parameter(Position = 0)]$Object, $ForegroundColor) $null = $ForegroundColor; $script:promoteEvents.Add("said: $Object") }
        }

        It 'names every other application the pool serves, reads the jobs of each whose folder is on disk, and only then stops' {
            $reports = Join-Path $TestDrive 'reports'
            New-Item -ItemType Directory -Path $reports -Force | Out-Null
            $gone = Join-Path $TestDrive 'gone'
            $script:Cdt58MissingDrive | Should -Not -BeNullOrEmpty -Because 'the test needs a drive letter this host does not have'
            $lost = "$($script:Cdt58MissingDrive):\lost"
            { Join-Path $lost 'config' -ErrorAction Stop } | Should -Throw -Because "the drive '$($script:Cdt58MissingDrive):' does not exist here, which is the case the on-disk guard is for"
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe -Exists { $script:promoteEvents.Add('exists probe'); $true } -State { 'Stopped' } -Others {
                $script:promoteEvents.Add('other-applications probe')
                [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = 'X:\prod' }
                [pscustomobject]@{ Location = 'Web/reports'; ApplicationPool = 'AUD-A38B-PROD'; PhysicalPath = $reports }
                [pscustomobject]@{ Location = 'Other/'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = '' }
                [pscustomobject]@{ Location = 'Other/gone'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = $gone }
                [pscustomobject]@{ Location = 'Other/lost'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = $lost }
                [pscustomobject]@{ Location = 'Web/elsewhere'; ApplicationPool = 'OtherPool'; PhysicalPath = $reports }
            }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            @($script:promoteEvents | Where-Object { $_ -like 'said: *  !  *' }) |
                Should -Be @("said:   !  App pool 'aud-a38b-prod' also serves 4 other IIS application(s), which stop with it: Web/reports with its files at '$reports'; Other/ with its files at ''; Other/gone with its files at '$gone'; Other/lost with its files at '$lost'.") -Because 'prod is at the folder, and the other pool''s application stops with its own pool'
            @($script:promoteEvents | Where-Object { $_ -like 'jobs: *' }) |
                Should -Be @("jobs: $reports\config X:\dev PlanOnly=False", 'jobs: X:\prod\config X:\dev PlanOnly=False') -Because 'the other application with a folder on disk is read from its own config folder with the build being promoted, before prod; one with no folder, a folder that is gone or a drive that is not there holds no jobs database'
            @($script:promoteEvents | Where-Object { $_ -like 'said: *Active bulk jobs of IIS application*' }) |
                Should -Be @("said:        Active bulk jobs of IIS application Web/reports, with its files at '$reports', which stops with the pool:")
            $report = $script:promoteEvents.IndexOf('other-applications probe')
            $report | Should -BeGreaterOrEqual 0 -Because "the test's probe is the one the report consulted"
            $script:promoteEvents.IndexOf("jobs: $reports\config X:\dev PlanOnly=False") | Should -BeGreaterThan $report
            $script:promoteEvents.IndexOf('applications probe') | Should -BeGreaterThan $script:promoteEvents.IndexOf('jobs: X:\prod\config X:\dev PlanOnly=False')
            $script:promoteEvents.IndexOf('verified stop: aud-a38b-prod') | Should -BeGreaterThan $script:promoteEvents.IndexOf('applications probe') -Because 'the operator is told what the stop takes down before it is stopped'
        }

        It 'says so when the pool serves nothing else, and reads only prod''s jobs' {
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe -Exists { $true } -State { 'Stopped' }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            $script:promoteEvents | Should -Contain 'other-applications probe'
            @($script:promoteEvents | Where-Object { $_ -like 'said: *serves*' }) |
                Should -Be @("said:        App pool 'aud-a38b-prod' serves no IIS application other than prod at 'X:\prod': stopping it stops nothing else.")
            @($script:promoteEvents | Where-Object { $_ -like 'said: *  !  *' }) | Should -BeNullOrEmpty -Because 'nothing else stops, so there is nothing to warn about'
            @($script:promoteEvents | Where-Object { $_ -like 'jobs: *' }) | Should -Be @('jobs: X:\prod\config X:\dev PlanOnly=False')
            $script:promoteEvents | Should -Contain 'verified stop: aud-a38b-prod'
        }

        It 'warns, and never refuses, when the listing cannot be read; the folder check reading the same listing refuses before the stop' {
            Set-Variable -Name Apply -Value $true
            $expected = "said:   !  Stopping app pool 'aud-a38b-prod' may stop other IIS applications too, and their active bulk jobs are not read: Cannot read the IIS sites and applications, so the applications app pool 'aud-a38b-prod' serves besides the one at 'X:\prod' cannot be listed: Access is denied"

            # The report's read alone failing: a warning, and the promotion goes on to the stop.
            $PSDefaultParameterValues = New-PoolProbe -Exists { $true } -State { 'Stopped' } -Others { $script:promoteEvents.Add('other-applications probe'); throw 'Access is denied' }
            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod' } | Should -Not -Throw
            $script:promoteEvents | Should -Contain 'other-applications probe'
            @($script:promoteEvents | Where-Object { $_ -like 'said: *may stop other IIS applications too*' }) | Should -Be @($expected)
            $script:promoteEvents | Should -Contain 'verified stop: aud-a38b-prod'

            # IIS unreadable, so the folder check cannot read it either: that check refuses, and nothing is stopped.
            $script:promoteEvents.Clear()
            $PSDefaultParameterValues = New-PoolProbe -Exists { $script:promoteEvents.Add('exists probe'); $true } -State { 'Stopped' } `
                -Serving { $script:promoteEvents.Add('applications probe'); throw 'Access is denied' } `
                -Others { $script:promoteEvents.Add('other-applications probe'); throw 'Access is denied' }
            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod' } |
                Should -Throw -ExpectedMessage "Cannot read the IIS sites and applications, so it cannot be confirmed that app pool 'aud-a38b-prod' is what serves 'X:\prod': Access is denied"
            @($script:promoteEvents | Where-Object { $_ -like 'said: *may stop other IIS applications too*' }) | Should -Be @($expected)
            $script:promoteEvents | Should -Contain 'applications probe'
            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
        }

        It 'sweep item 36: in a dry run prints the plan lines first, then makes the same IIS reads and prints their answers, reading no jobs with the tool' {
            Set-Variable -Name Apply -Value $false
            $PSDefaultParameterValues = New-PoolProbe -Exists { $script:promoteEvents.Add('exists probe'); $true } -State { 'Stopped' } -Others {
                $script:promoteEvents.Add('other-applications probe')
                [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = 'X:\prod' }
                [pscustomobject]@{ Location = 'Web/reports'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = $TestDrive }
            }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            $plans = @($script:promoteEvents | Where-Object { $_ -like 'plan: *' })
            $plans[0] | Should -BeExactly 'plan: Get-AppPoolOtherApplication -Name aud-a38b-prod -PhysicalPath X:\prod (name the IIS applications this pool serves besides prod, which stop with it, and read their active bulk jobs)'
            $plans[1] | Should -BeLike 'plan: Assert-AppPoolServesPath -Name aud-a38b-prod *'
            $script:promoteEvents.IndexOf('other-applications probe') | Should -BeGreaterThan $script:promoteEvents.IndexOf($plans[-1])
            @($script:promoteEvents | Where-Object { $_ -like 'jobs: *' }) | Should -Be @('jobs: X:\prod\config X:\dev PlanOnly=True', "jobs: $(Join-Path $TestDrive 'config') X:\dev PlanOnly=True") -Because 'the other application''s jobs are a plan line too: a dry run runs no db tool'
            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
        }

        It 'sweep item 36: in a dry run that cannot read IIS, says the checks were not run and reads nothing' {
            Set-Variable -Name Apply -Value $false
            $PSDefaultParameterValues = New-PoolProbe -Exists { $true } -State { 'Stopped' }
            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod' -PlanIisUnavailable 'this session is not elevated'
            $script:promoteEvents | Should -Not -Contain 'other-applications probe'
            $script:promoteEvents | Should -Not -Contain 'applications probe'
            ($script:promoteEvents -join "`n") | Should -BeLike '*said:*IIS checks before the stop were NOT run in this dry run: this session is not elevated*'
        }

        It 'sweep item 36: in a dry run prints a refusal the real run would make, and throws nothing' {
            Set-Variable -Name Apply -Value $false
            $PSDefaultParameterValues = New-PoolProbe -Exists { $true } -State { 'Stopped' } -Serving {
                $script:promoteEvents.Add('applications probe')
                [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38c-real-prod'; PhysicalPath = 'X:\prod' }
            }
            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -PublishPath 'X:\prod' } | Should -Not -Throw
            ($script:promoteEvents -join "`n") | Should -BeLike "*said:*a real promotion REFUSES here, before stopping anything*Web/prod runs under 'aud-a38c-real-prod'*"
        }

        It 'reports once in the apply path, straight after its step line, before the jobs, the folder check and the stop (AST)' {
            $stop = Get-PromoteFunction 'Stop-AppPoolChecked'
            $reports = @(Get-PromoteCommand 'Write-AppPoolSharingReport')
            # Sweep item 36: and once in the dry run, with -PlanOnly.
            $reports.Count | Should -Be 2 -Because 'the promotion reports once in each path of its one stop step'
            @($reports | Where-Object { $_.Extent.Text -eq 'Write-AppPoolSharingReport -Name $Name -PublishPath $PublishPath -AppPath $AppPath -PlanOnly' }).Count | Should -Be 1
            $reports = @($reports | Where-Object { $_.Extent.Text -eq 'Write-AppPoolSharingReport -Name $Name -PublishPath $PublishPath -AppPath $AppPath' })
            $reports.Count | Should -Be 1
            $statements = @($stop.Body.EndBlock.Statements)
            $at = [array]::IndexOf($statements, $reports[0].Parent)
            $at | Should -BeGreaterThan 0 -Because 'the call is a statement of the stop step itself, not of a branch or a block'
            $statements[$at - 1].Extent.Text | Should -BeExactly 'Write-Step "Stopping prod app pool: $Name"'
            $after = @($statements | Select-Object -Skip ($at + 1) | ForEach-Object { $_.Extent.Text }) -join "`n"
            foreach ($later in 'Assert-NoActiveBulkJobsBeforeRecycle -ConfigDir $ConfigDir -AppPath $AppPath | Out-Null', '$null = Assert-AppPoolServesPath -Name $Name', '$poolState = Stop-AppPoolVerified -Name $Name') {
                $after | Should -Match ([regex]::Escape($later)) -Because 'the report comes before it'
            }
            $helper = @(Get-PromoteCommand 'Get-AppPoolOtherApplication')
            $helper.Count | Should -Be 1 -Because 'the report is the only caller, and it asks the shared module'
            $sharing = Get-PromoteFunction 'Write-AppPoolSharingReport'
            $helper[0].Extent.StartOffset | Should -BeGreaterThan $sharing.Extent.StartOffset
            $helper[0].Extent.EndOffset | Should -BeLessThan $sharing.Extent.EndOffset
        }
    }

    Context 'aud-a38c: the pool it stops is the pool that serves prod' {

        # Confirming that the NAMED pool stopped proves nothing when prod's folder is served by
        # a different one. The review of aud-a35 found this in deploy.ps1; the promotion had no
        # check at all.

        It 'refuses a prod folder served by another pool, before stopping anything' {
            # THE FINDING: a correctly spelled but wrong pool name was stopped, confirmed
            # stopped, and the mirror ran over prod still serving under its real pool.
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe `
                -Exists { $script:promoteEvents.Add('exists probe'); $true } `
                -State { 'Stopped' } `
                -Serving {
                    $script:promoteEvents.Add('applications probe')
                    [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38c-real-prod'; PhysicalPath = 'X:\prod' }
                }

            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -PublishPath 'X:\prod' } |
                Should -Throw -ExpectedMessage "*'X:\prod'*Web/prod runs under 'aud-a38c-real-prod'*Stopping 'aud-a38b-prod' would leave that application running*"
            $script:promoteEvents | Should -Contain 'applications probe'
            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
        }

        It 'asks IIS after the jobs warning and before the stop' {
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe -Exists { $script:promoteEvents.Add('exists probe'); $true } -State { 'Stopped' }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            $jobs = $script:promoteEvents.IndexOf('jobs: X:\prod\config X:\dev PlanOnly=False')
            $binding = $script:promoteEvents.IndexOf('applications probe')
            $exists = $script:promoteEvents.IndexOf('exists probe')
            $jobs | Should -BeGreaterOrEqual 0
            $binding | Should -BeGreaterThan $jobs
            $exists | Should -BeGreaterThan $binding
        }

        It 'sweep item 36: in a dry run prints the check, then makes it and prints the answer, and stops nothing' {
            Set-Variable -Name Apply -Value $false
            $PSDefaultParameterValues = New-PoolProbe -Exists { $script:promoteEvents.Add('exists probe'); $true } -State { 'Stopped' }

            Stop-AppPoolChecked -Name 'aud-a38b-prod' -ConfigDir 'X:\prod\config' -AppPath 'X:\dev' -PublishPath 'X:\prod'

            $script:promoteEvents | Should -Contain 'applications probe' -Because 'the dry run makes the real run''s read-only IIS check'
            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
            # aud-a38j: the plan line states the rule the promotion applies, nested nodes included.
            @($script:promoteEvents | Where-Object { $_ -like 'plan: Assert-AppPoolServesPath *' }) |
                Should -Be @('plan: Assert-AppPoolServesPath -Name aud-a38b-prod -PhysicalPath X:\prod -NestedNodes Refuse (refuse unless IIS serves that folder from this pool and no other, and nothing else is rooted inside it: the mirror replaces the whole folder)')
        }

        It 'aud-a38j: refuses a prod folder with a node rooted inside it under the same pool, before stopping anything' {
            # The promotion mirrors over the prod folder, so it states -NestedNodes Refuse: the nested
            # node is refused although it runs under the prod pool itself.
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe `
                -Exists { $script:promoteEvents.Add('exists probe'); $true } `
                -State { 'Stopped' } `
                -Serving {
                    $script:promoteEvents.Add('applications probe')
                    [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = 'X:\prod' }
                    [pscustomobject]@{ Location = 'Web/prod/reports'; ApplicationPool = 'aud-a38b-prod'; PhysicalPath = 'X:\prod\reports' }
                }

            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -PublishPath 'X:\prod' } | Should -Throw -ExpectedMessage '*Web/prod/reports*'
            $script:promoteEvents | Should -Contain 'applications probe'
            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
        }

        It 'aud-a38k: refuses a prod folder nothing in IIS serves in the mirror''s terms, before stopping anything' {
            # The promotion mirrors over the prod folder next, so it states -NestedNodes Refuse and its
            # refusals still say what the mirror would do; only the cutover's wording changed.
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe `
                -Exists { $script:promoteEvents.Add('exists probe'); $true } `
                -State { 'Stopped' } `
                -Serving {
                    $script:promoteEvents.Add('applications probe')
                    [pscustomobject]@{ Location = 'Web/'; ApplicationPool = 'DefaultAppPool'; PhysicalPath = 'X:\inetpub' }
                }

            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -PublishPath 'X:\prod' } |
                Should -Throw -ExpectedMessage "*No IIS site or application has its files at 'X:\prod'*Refusing to replace files that may still be served."
            $script:promoteEvents | Should -Contain 'applications probe'
            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
        }

        It 'aud-a38k: refuses a prod folder another pool serves in the mirror''s terms, before stopping anything' {
            Set-Variable -Name Apply -Value $true
            $PSDefaultParameterValues = New-PoolProbe `
                -Exists { $script:promoteEvents.Add('exists probe'); $true } `
                -State { 'Stopped' } `
                -Serving {
                    $script:promoteEvents.Add('applications probe')
                    [pscustomobject]@{ Location = 'Web/prod'; ApplicationPool = 'aud-a38c-real-prod'; PhysicalPath = 'X:\prod' }
                }

            { Stop-AppPoolChecked -Name 'aud-a38b-prod' -PublishPath 'X:\prod' } |
                Should -Throw -ExpectedMessage "*Stopping 'aud-a38b-prod' would leave that application running while its files are replaced.*"
            $script:promoteEvents | Should -Contain 'applications probe'
            $script:promoteEvents | Should -Not -Contain 'exists probe'
            $script:promoteEvents | Should -Not -Contain 'verified stop: aud-a38b-prod'
        }

        It 'checks the folder the mirror replaces, inside the stop step, before the stop' {
            # Sweep item 36: twice - the dry run's read and the real run's - both inside the stop step.
            $checks = @(Get-PromoteCommand 'Assert-AppPoolServesPath')
            $checks.Count | Should -Be 2
            foreach ($check in $checks) { $check.Extent.Text | Should -Be 'Assert-AppPoolServesPath -Name $Name -PhysicalPath $PublishPath -NestedNodes Refuse' }

            $stopStep = Get-PromoteFunction 'Stop-AppPoolChecked'
            $verified = @(Get-PromoteCommand 'Stop-AppPoolVerified')[0]
            foreach ($check in $checks) {
                $check.Extent.StartOffset | Should -BeGreaterThan $stopStep.Extent.StartOffset
                $check.Extent.EndOffset | Should -BeLessThan $verified.Extent.StartOffset
            }

            # ... and the folder it is handed is the one the mirror writes into.
            @(Get-PromoteCommand 'Stop-AppPoolChecked')[0].Extent.Text | Should -Match '-PublishPath \$prod\b'
        }
    }

    Context 'the call site' {

        It 'imports AppPoolControl from beside the script' {
            $script:PromoteText | Should -Match '(?m)^Import-Module \(Join-Path \$PSScriptRoot ''AppPoolControl\.psm1''\) -Force'
        }

        It 'calls Stop-WebAppPool nowhere in the promotion' {
            @(Get-PromoteCommand 'Stop-WebAppPool').Count | Should -Be 0
        }

        It 'stops the pool through Stop-AppPoolVerified, once, inside the stop step' {
            $verified = @(Get-PromoteCommand 'Stop-AppPoolVerified')
            $verified.Count | Should -Be 1
            $verified[0].Extent.Text | Should -Be 'Stop-AppPoolVerified -Name $Name'

            $stopStep = Get-PromoteFunction 'Stop-AppPoolChecked'
            $verified[0].Extent.StartOffset | Should -BeGreaterThan $stopStep.Extent.StartOffset
            $verified[0].Extent.EndOffset | Should -BeLessThan $stopStep.Extent.EndOffset
        }

        It 'stops the prod pool first in the promotion try, before any robocopy writes into prod, and rolls back only once the mirror started (sweep item 38)' {
            $stops = @(Get-PromoteCommand 'Stop-AppPoolChecked')
            $stops.Count | Should -Be 1
            $stop = $stops[0]
            $stop.Extent.Text | Should -Match '^Stop-AppPoolChecked -Name \$ProdAppPoolName '

            # Sweep item 38: the first statement of the try whose finally restarts prod, so a stop that
            # times out is answered with a restart. aud-a38b's rule - a refusal there is never answered
            # with a rollback - is kept by $mirrorStarted, set only after the stop and read by the catch.
            $try = $stop.Parent.Parent.Parent
            $try | Should -BeOfType ([System.Management.Automation.Language.TryStatementAst])
            [object]::ReferenceEquals($try.Parent, $script:PromoteAst.EndBlock) | Should -BeTrue -Because 'the try is a statement of the script body'
            [object]::ReferenceEquals(@($try.Body.Statements)[0], $stop.Parent) | Should -BeTrue
            @($try.Body.Statements)[1].Extent.Text | Should -BeExactly '$mirrorStarted = $true'
            $catchFirst = @($try.CatchClauses[0].Body.Statements | Where-Object { $_ -is [System.Management.Automation.Language.IfStatementAst] })[0]
            $catchFirst.Clauses[0].Item1.Extent.Text | Should -BeExactly '-not $mirrorStarted'
            $catchFirst.Clauses[0].Item2.Extent.Text | Should -Not -Match 'robocopy'

            # Every robocopy whose DESTINATION is prod: the promotion mirror and the rollback.
            # The backup copy reads from prod and is meant to run while prod is still serving.
            $intoProd = @(
                foreach ($copy in Get-PromoteCommand 'robocopy') {
                    if ($copy.CommandElements.Count -ge 3 -and $copy.CommandElements[2].Extent.Text -eq '$prod') { $copy }
                }
                foreach ($copy in Get-PromoteCommand 'Invoke-RobocopyChecked') {
                    $arguments = $copy.Find({ param($node) $node -is [System.Management.Automation.Language.ArrayLiteralAst] }, $true)
                    if ($arguments -and $arguments.Elements.Count -ge 2 -and $arguments.Elements[1].Extent.Text -eq '$prod') { $copy }
                }
            )
            $intoProd.Count | Should -Be 2 -Because 'the promotion mirror and the rollback both write into prod'
            foreach ($copy in $intoProd) {
                $copy.Extent.StartOffset | Should -BeGreaterThan $stop.Extent.EndOffset `
                    -Because "line $($copy.Extent.StartLineNumber) writes into prod"
            }
        }
    }
}

Describe 'Assert-AppPoolServesPath' {

    # aud-a38c. Before a pool is stopped and a folder mirrored over, ask IIS which pools serve
    # that folder. Driven through -ApplicationsProbe; the default reads Get-Website,
    # Get-WebApplication and (aud-a38f) Get-WebConfiguration for virtual directories.

    BeforeAll {
        function Get-IisEntry {
            param([string]$Location, [string]$ApplicationPool, [string]$PhysicalPath)
            [pscustomobject]@{ Location = $Location; ApplicationPool = $ApplicationPool; PhysicalPath = $PhysicalPath }
        }
    }

    It 'passes, and returns what serves the folder, when the named pool alone serves it' {
        $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/' -ApplicationPool 'DefaultAppPool' -PhysicalPath 'D:\sites'
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
            })

        $result.Count | Should -Be 1
        $result[0].Location | Should -Be 'Web/App'
    }

    It 'refuses when the folder is served by a different pool, and says which and where' {
        # THE FINDING.
        {
            Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'RealPool' -PhysicalPath 'D:\sites\App'
            }
        } | Should -Throw -ExpectedMessage "*'D:\sites\App'*Web/App runs under 'RealPool'*Stopping 'ProdPool' would leave that application running*"
    }

    It 'refuses when any one of several applications on the folder runs under another pool' {
        {
            Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                Get-IisEntry -Location 'Other/App' -ApplicationPool 'OtherPool' -PhysicalPath 'D:\sites\App'
            }
        } | Should -Throw -ExpectedMessage "*Other/App runs under 'OtherPool'*"
    }

    It 'recognises the same folder however IIS spells it' {
        # Case, forward slashes, a trailing separator, a dot segment, an environment variable.
        $env:AUD_A38C_ROOT = 'D:\sites'
        try {
            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'A/' -ApplicationPool 'ProdPool' -PhysicalPath 'd:/SITES/app/'
                    Get-IisEntry -Location 'B/' -ApplicationPool 'ProdPool' -PhysicalPath '%AUD_A38C_ROOT%\App'
                    Get-IisEntry -Location 'C/' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\.\App\'
                })
        } finally {
            Remove-Item -Path Env:\AUD_A38C_ROOT -ErrorAction SilentlyContinue
        }

        $result.Count | Should -Be 3
    }

    It 'does not mistake a sibling folder that shares a prefix for the folder' {
        # ...\AppDev starts with ...\App. A prefix test reads the sibling's pool as serving this
        # folder - refusing a correct promotion here, accepting a wrong one in the next test.
        $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/AppDev' -ApplicationPool 'DevPool' -PhysicalPath 'D:\sites\AppDev'
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
            })

        $result.Count | Should -Be 1
        $result[0].Location | Should -Be 'Web/App'
    }

    It 'fails closed when nothing in IIS serves the folder, and lists what IIS reported' {
        # deploy.ps1's check lets an empty answer through. Here, if nothing can be shown to
        # serve the folder, stopping the named pool cannot be shown to stop what runs from it.
        {
            Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/AppDev' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\AppDev'
            }
        } | Should -Throw -ExpectedMessage "*No IIS site or application has its files at 'D:\sites\App'*IIS reported 1: Web/AppDev at 'D:\sites\AppDev' under 'ProdPool'*"
    }

    It 'fails closed when IIS reports nothing at all' {
        { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe { } } |
            Should -Throw -ExpectedMessage '*IIS reported no sites or applications at all*'
    }

    It 'fails closed when IIS cannot be read, and says why' {
        { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe { throw 'Cannot read configuration file' } } |
            Should -Throw -ExpectedMessage "*Cannot read the IIS sites and applications*'ProdPool'*Cannot read configuration file*"
    }

    It 'compares pool names without regard to case, as deploy.ps1''s check does' {
        $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'PRODPOOL' -PhysicalPath 'D:\sites\App'
            })

        $result.Count | Should -Be 1
    }

    Context 'aud-a38f: the mirror replaces the whole tree, so everything IIS serves inside it counts' {

        # robocopy /MIR replaces everything under the folder, not only the folder's own files. An
        # application or virtual directory rooted INSIDE it and served by another pool keeps running
        # while its files are replaced. Inside means at the folder or below a separator after it:
        # ...\AppDev shares the prefix and is still a sibling.

        It 'refuses when an application nested inside the folder runs under another pool, and names it' {
            # THE FINDING.
            {
                Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/App/Admin' -ApplicationPool 'OtherPool' -PhysicalPath 'D:\sites\App\Admin'
                }
            } | Should -Throw -ExpectedMessage "*'D:\sites\App'*Web/App/Admin runs under 'OtherPool', with its files at 'D:\sites\App\Admin'*"
        }

        It 'does not count a folder that only shares the prefix as inside the folder' {
            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/AppDev' -ApplicationPool 'DevPool' -PhysicalPath 'D:\sites\AppDev'
                    Get-IisEntry -Location 'Web/AppDev/Admin' -ApplicationPool 'DevPool' -PhysicalPath 'D:\sites\AppDev\Admin'
                    Get-IisEntry -Location 'Old/' -ApplicationPool 'OldPool' -PhysicalPath 'D:\sites\App.old'
                })

            ($result | ForEach-Object Location) -join ',' | Should -Be 'Web/App'
        }

        It 'counts a virtual directory inside the folder, under the pool of whatever owns it' {
            {
                Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/media' -ApplicationPool 'SitePool' -PhysicalPath 'D:\sites\App\wwwroot\media'
                }
            } | Should -Throw -ExpectedMessage "*Web/media runs under 'SitePool', with its files at 'D:\sites\App\wwwroot\media'*"
        }

        It 'still refuses when something inside the folder is served but nothing at the folder itself' {
            # A parent folder named by mistake: /MIR would replace everything under it, the siblings
            # of the application included, so a nested match is not "what serves the folder".
            {
                Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                }
            } | Should -Throw -ExpectedMessage "*No IIS site or application has its files at 'D:\sites'*"
        }
    }

    Context 'aud-a38i: nothing may be rooted inside the folder, whatever pool serves it' {

        # Under aud-a38f a node nested inside the folder passed when it ran under the named pool.
        # Stopping that pool stops the node too, which is why it looked safe, but robocopy /MIR then
        # replaces the node's files with the publish output, or purges them because the output does
        # not have them - and the run reports success. The same-pool-at-the-folder pass is the first
        # test of this Describe, unchanged; siblings sharing the prefix are not inside (aud-a38f).

        It 'refuses an application nested inside the folder under the same pool, and says the mirror would replace or purge it' {
            # THE FINDING. This passed under aud-a38f.
            {
                Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/' -ApplicationPool 'DefaultAppPool' -PhysicalPath 'D:\sites'
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/App/Admin' -ApplicationPool 'ProdPool' -PhysicalPath 'd:/SITES/app/admin/'
                }
            } | Should -Throw -ExpectedMessage "*inside 'D:\sites\App'*Web/App/Admin runs under 'ProdPool', with its files at 'd:/SITES/app/admin/'*replace or purge*"
        }

        It 'refuses a virtual directory nested inside the folder under the same pool' {
            {
                Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/App/assets' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App\wwwroot\assets'
                }
            } | Should -Throw -ExpectedMessage "*Web/App/assets runs under 'ProdPool', with its files at 'D:\sites\App\wwwroot\assets'*replace or purge*"
        }

        It 'names every node inside the folder in one refusal, whatever pool each runs under' {
            # One refusal for all of them: told only about the node under another pool, an operator
            # would move it to the named pool and be refused again for the same folder.
            {
                Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/App/Admin' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App\Admin'
                    Get-IisEntry -Location 'Web/media' -ApplicationPool 'SitePool' -PhysicalPath 'D:\sites\App\wwwroot\media'
                }
            } | Should -Throw -ExpectedMessage "*Web/App/Admin runs under 'ProdPool', with its files at 'D:\sites\App\Admin'; Web/media runs under 'SitePool', with its files at 'D:\sites\App\wwwroot\media'*"
        }
    }

    Context 'aud-a38j: every caller states the nested-node rule, and Allow is the aud-a38f rule' {

        # The aud-a38i refusal is right for a caller that mirrors the folder and wrong for one that
        # never does (the cutover). -NestedNodes has no default, so each caller says which it is.

        It 'fails binding when a caller does not say, and never reads IIS' {
            # In a runspace with no host a missing mandatory parameter is an error; in this one it
            # could be a prompt. The probe counts whether the function body ever ran.
            $module = (Resolve-Path $script:ModulePath).Path
            $ps = [powershell]::Create()
            try {
                $null = $ps.AddScript(@"
Import-Module '$module' -Force
`$global:probeAsked = 0
Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -ApplicationsProbe { `$global:probeAsked++; [pscustomobject]@{ Location = 'Web/App'; ApplicationPool = 'ProdPool'; PhysicalPath = 'D:\sites\App' } }
`$global:probeAsked
"@)
                $output = @($ps.Invoke())
                $errors = @($ps.Streams.Error)
            } finally {
                $ps.Dispose()
            }

            @($errors | Where-Object { $_.FullyQualifiedErrorId -like 'MissingMandatoryParameter,*' }).Count | Should -Be 1
            $output[-1] | Should -Be 0 -Because 'the function never ran, so IIS was never asked'
        }

        It 'declares -NestedNodes mandatory, limited to Refuse and Allow, with no default' {
            $command = Get-Command Assert-AppPoolServesPath -Module AppPoolControl
            $parameter = $command.Parameters['NestedNodes']
            @($parameter.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory }).Count | Should -Be 1
            $sets = @($parameter.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] })
            $sets.Count | Should -Be 1
            @($sets[0].ValidValues) | Should -Be @('Refuse', 'Allow')
            $declared = @($command.ScriptBlock.Ast.FindAll({
                        param($node)
                        $node -is [System.Management.Automation.Language.ParameterAst] -and $node.Name.VariablePath.UserPath -eq 'NestedNodes'
                    }, $true))
            $declared.Count | Should -Be 1
            $declared[0].DefaultValue | Should -BeNullOrEmpty -Because 'a default would choose the rule for a caller that did not'
        }

        It 'with Allow, passes nodes nested inside the folder under the named pool, and returns them with the folder''s own' {
            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Allow -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/' -ApplicationPool 'DefaultAppPool' -PhysicalPath 'D:\sites'
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/App/Admin' -ApplicationPool 'ProdPool' -PhysicalPath 'd:/SITES/app/admin/'
                    Get-IisEntry -Location 'Web/App/assets' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App\wwwroot\assets'
                    Get-IisEntry -Location 'Web/AppDev' -ApplicationPool 'DevPool' -PhysicalPath 'D:\sites\AppDev'
                })

            ($result | ForEach-Object Location) -join ',' | Should -Be 'Web/App,Web/App/Admin,Web/App/assets'
        }

        It 'with Allow, still refuses a node nested inside the folder under another pool, and blames only it' {
            $err = $null
            try {
                $null = Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Allow -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                    Get-IisEntry -Location 'Web/App/Admin' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App\Admin'
                    Get-IisEntry -Location 'Web/media' -ApplicationPool 'SitePool' -PhysicalPath 'D:\sites\App\wwwroot\media'
                }
            } catch { $err = "$_" }

            $err | Should -Not -BeNullOrEmpty -Because 'stopping the named pool would leave the other pool serving from inside the folder'
            $err | Should -BeLike '*Web/media*'
            $err | Should -Not -BeLike '*Web/App/Admin*' -Because 'a nested node under the named pool is allowed'
        }

        It 'with Allow, still refuses a folder another pool serves' {
            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Allow -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'RealPool' -PhysicalPath 'D:\sites\App'
                } } | Should -Throw -ExpectedMessage '*Web/App*'
        }

        It 'with Allow, still refuses when nothing is at the folder itself' {
            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites' -NestedNodes Allow -ApplicationsProbe {
                    Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\App'
                } } | Should -Throw -ExpectedMessage "*'D:\sites'*"
        }

        It 'with Allow, still refuses when IIS cannot be read' {
            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Allow -ApplicationsProbe { throw 'Cannot read configuration file' } } |
                Should -Throw -ExpectedMessage '*Cannot read configuration file*'
        }
    }

    Context 'aud-a38k: each refusal ends in the terms of the rule the caller named' {

        # The rule a caller states (aud-a38j) also decides how a refusal ends: one that mirrors is told
        # what the mirror would do to files still being served; one that replaces nothing (the cutover)
        # is told that nothing will be stopped. Exact text, so a clause that drifts back is seen.

        BeforeAll {
            function Get-Refusal {
                param([string]$NestedNodes, [scriptblock]$Probe)
                try {
                    $null = Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes $NestedNodes -ApplicationsProbe $Probe
                } catch {
                    return $_.Exception.Message
                }
                throw "Assert-AppPoolServesPath -NestedNodes $NestedNodes did not refuse"
            }

            $script:NothingAtTheFolder = { Get-IisEntry -Location 'Web/AppDev' -ApplicationPool 'ProdPool' -PhysicalPath 'D:\sites\AppDev' }
            $script:AnotherPoolAtTheFolder = { Get-IisEntry -Location 'Web/App' -ApplicationPool 'RealPool' -PhysicalPath 'D:\sites\App' }
        }

        It 'with Refuse, refuses a folder nothing serves in the mirror''s terms, as before' {
            Get-Refusal Refuse $script:NothingAtTheFolder |
                Should -BeExactly "No IIS site or application has its files at 'D:\sites\App', so it cannot be confirmed that stopping app pool 'ProdPool' stops what runs from them. IIS reported 1: Web/AppDev at 'D:\sites\AppDev' under 'ProdPool'. Refusing to replace files that may still be served."
        }

        It 'with Allow, refuses a folder nothing serves without a word about replacing files, and says nothing will be stopped' {
            Get-Refusal Allow $script:NothingAtTheFolder |
                Should -BeExactly "No IIS site or application has its files at 'D:\sites\App', so it cannot be confirmed that stopping app pool 'ProdPool' stops what runs from them. IIS reported 1: Web/AppDev at 'D:\sites\AppDev' under 'ProdPool'. IIS does not show 'ProdPool' serving 'D:\sites\App', so nothing will be stopped."
        }

        It 'with Refuse, refuses a folder another pool serves in the mirror''s terms, as before' {
            Get-Refusal Refuse $script:AnotherPoolAtTheFolder |
                Should -BeExactly "Files at 'D:\sites\App' are served by an app pool other than 'ProdPool': Web/App runs under 'RealPool', with its files at 'D:\sites\App'. Stopping 'ProdPool' would leave that application running while its files are replaced. Name the pool that serves them, or fix the binding."
        }

        It 'with Allow, refuses a folder another pool serves without a word about replacing files, and says nothing will be stopped' {
            Get-Refusal Allow $script:AnotherPoolAtTheFolder |
                Should -BeExactly "Files at or under 'D:\sites\App' are served by an app pool other than 'ProdPool': Web/App runs under 'RealPool', with its files at 'D:\sites\App'. Stopping 'ProdPool' would leave that application running, so nothing will be stopped. Name the pool that serves them, or fix the binding."
        }

        It 'refuses an IIS it cannot read in the same words under either rule' {
            $unreadable = { throw 'Cannot read configuration file' }
            $refuse = Get-Refusal Refuse $unreadable
            $refuse | Should -BeExactly "Cannot read the IIS sites and applications, so it cannot be confirmed that app pool 'ProdPool' is what serves 'D:\sites\App': Cannot read configuration file"
            Get-Refusal Allow $unreadable | Should -BeExactly $refuse
        }
    }

    Context 'aud-a38f: the default probe reads virtual directories too' {

        # The default reads Get-Website and Get-WebApplication as before and, for every application
        # (a site's root one included), Get-WebConfiguration under the application's XPath plus
        # /virtualDirectory. cdt-61: that XPath is built from the site's name and the application's
        # path. The stand-ins have the shapes WebAdministration gives under Windows PowerShell 5.1,
        # as its IL on the deploy host builds them (cdt-61's record): a Get-Website object carries no
        # ItemXPath; a Get-WebApplication object does, being what Get-WebConfiguration returns. They
        # pin what the probe asks and what it does with the answer, not that real IIS gives it.

        BeforeAll {
            # Defined in the module's own scope, where the default probe resolves commands first,
            # and removed again after this block.
            InModuleScope AppPoolControl {
                function script:Get-Website {
                    # cdt-61: no ItemXPath, as Windows PowerShell 5.1 gives a site.
                    [pscustomobject]@{ name = $script:AudA38fSiteName; applicationPool = 'SitePool'; physicalPath = 'D:\sites' }
                }
                function script:Get-WebApplication {
                    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '',
                        Justification = 'The probe passes -Site; the stand-in knows one site')]
                    param([string]$Site)
                    [pscustomobject]@{ path = '/App'; applicationPool = 'ProdPool'; PhysicalPath = 'D:\sites\App'; ItemXPath = "/system.applicationHost/sites/site[@name='$script:AudA38fSiteName' and @id='1']/application[@path='/App']" }
                }
                function script:Get-WebConfiguration {
                    [CmdletBinding()]
                    param([string]$PSPath, [string]$Filter)
                    if ($PSPath -ne 'MACHINE/WEBROOT/APPHOST') { throw "unexpected -PSPath '$PSPath'" }
                    $script:AudA38fFilters.Add($Filter)
                    # cdt-61: a read that reports an error as well as answering; only -ErrorAction Stop
                    # makes the error a throw.
                    if ($script:AudA38fErrors.ContainsKey($Filter)) { Write-Error $script:AudA38fErrors[$Filter] }
                    # A filter that matches nothing writes nothing, as the cmdlet does - not a $null.
                    if ($script:AudA38fDirectories.ContainsKey($Filter)) { $script:AudA38fDirectories[$Filter] }
                }
            }

            function Initialize-IisDirectory {
                param([hashtable]$Map, [string]$SiteName = 'Web', [hashtable]$Errors = @{})
                InModuleScope AppPoolControl -Parameters @{ Map = $Map; SiteName = $SiteName; Errors = $Errors } {
                    param($Map, $SiteName, $Errors)
                    $script:AudA38fDirectories = $Map
                    $script:AudA38fSiteName = $SiteName
                    $script:AudA38fErrors = $Errors
                    $script:AudA38fFilters = [System.Collections.Generic.List[string]]::new()
                }
            }

            function Get-IisFilterAsked {
                InModuleScope AppPoolControl { $script:AudA38fFilters.ToArray() }
            }

            $script:RootDirectories = "/system.applicationHost/sites/site[@name='Web']/application[@path='/']/virtualDirectory"
            $script:AppDirectories = "/system.applicationHost/sites/site[@name='Web']/application[@path='/App']/virtualDirectory"
        }

        AfterAll {
            InModuleScope AppPoolControl {
                Remove-Item -Path 'function:Get-Website', 'function:Get-WebApplication', 'function:Get-WebConfiguration' -ErrorAction SilentlyContinue
                Remove-Variable -Name AudA38fDirectories, AudA38fSiteName, AudA38fErrors, AudA38fFilters -Scope Script -ErrorAction SilentlyContinue
            }
        }

        It 'cdt-61: reads each application''s virtual directories by a filter built from the site''s name and the application''s path, for a site with no ItemXPath' {
            # THE FINDING. Windows PowerShell 5.1's Get-Website objects carry no ItemXPath. The probe
            # read the site's, strict mode threw, and every deploy refused before its stop.
            Initialize-IisDirectory @{
                $script:RootDirectories = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' })
                $script:AppDirectories  = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites\App' })
            }
            (InModuleScope AppPoolControl { $null -eq @(Get-Website)[0].PSObject.Properties['ItemXPath'] }) |
                Should -BeTrue -Because 'the stand-in site has the shape Windows PowerShell 5.1 gives'

            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse)

            ($result | ForEach-Object { "$($_.Location)|$($_.ApplicationPool)|$($_.PhysicalPath)" }) -join ',' |
                Should -BeExactly 'Web/App|ProdPool|D:\sites\App'
            (Get-IisFilterAsked) -join ' ; ' | Should -BeExactly "$script:RootDirectories ; $script:AppDirectories" -Because 'the site root''s application and then each application, each named as IIS reported it'
        }

        It 'cdt-61: writes a name holding a single quote in double quotes, and refuses one holding both quote characters' {
            Initialize-IisDirectory -SiteName "Bob's Web" -Map @{
                "/system.applicationHost/sites/site[@name=`"Bob's Web`"]/application[@path='/']/virtualDirectory"    = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' })
                "/system.applicationHost/sites/site[@name=`"Bob's Web`"]/application[@path='/App']/virtualDirectory" = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites\App' })
            }
            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse)
            ($result | ForEach-Object Location) -join ',' | Should -BeExactly "Bob's Web/App"

            Initialize-IisDirectory -SiteName "Bob's `"Web`"" -Map @{}
            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse } |
                Should -Throw -ExpectedMessage '*Cannot read the IIS sites and applications*holds both quote characters*'
            @(Get-IisFilterAsked).Count | Should -Be 0 -Because 'no filter that cannot name the site is sent'
        }

        It 'cdt-61: refuses when the virtual-directory read reports an error, though it also listed a root virtual directory' {
            Initialize-IisDirectory -Map @{
                $script:RootDirectories = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' })
                $script:AppDirectories  = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites\App' })
            } -Errors @{ $script:AppDirectories = 'The configuration section cannot be read' }

            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse } |
                Should -Throw -ExpectedMessage '*Cannot read the IIS sites and applications*The configuration section cannot be read*'
        }

        It 'finds a virtual directory of the site root pointing inside the folder, and refuses its pool' {
            Initialize-IisDirectory @{
                $script:RootDirectories = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' }, [pscustomobject]@{ path = '/media'; physicalPath = 'D:\sites\App\media' })
                $script:AppDirectories  = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites\App' })
            }

            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse } |
                Should -Throw -ExpectedMessage "*Web/media runs under 'SitePool', with its files at 'D:\sites\App\media'*"
        }

        It 'reads an application''s own virtual directories under that application''s pool' {
            # The virtual directory points AT the folder, so it passes only when it is held to the
            # application's pool and not the site's. Until aud-a38i it pointed inside the folder;
            # that now refuses whatever the pool (the next test).
            Initialize-IisDirectory @{
                $script:RootDirectories = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' })
                $script:AppDirectories  = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites\App' }, [pscustomobject]@{ path = '/assets'; physicalPath = 'D:\sites\App' })
            }

            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse)
            ($result | ForEach-Object Location) -join ',' | Should -Be 'Web/App,Web/App/assets'
        }

        It 'aud-a38i: refuses an application''s own virtual directory inside the folder, though it runs under the named pool' {
            Initialize-IisDirectory @{
                $script:RootDirectories = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' })
                $script:AppDirectories  = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites\App' }, [pscustomobject]@{ path = '/assets'; physicalPath = 'D:\sites\App\assets' })
            }

            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse } |
                Should -Throw -ExpectedMessage "*Web/App/assets runs under 'ProdPool', with its files at 'D:\sites\App\assets'*replace or purge*"
        }

        It 'aud-a38j: with Allow, passes an application''s own virtual directory inside the folder, under that application''s pool' {
            Initialize-IisDirectory @{
                $script:RootDirectories = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' })
                $script:AppDirectories  = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites\App' }, [pscustomobject]@{ path = '/assets'; physicalPath = 'D:\sites\App\assets' })
            }

            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Allow)
            ($result | ForEach-Object Location) -join ',' | Should -Be 'Web/App,Web/App/assets'
        }

        It 'refuses when an application''s virtual directories cannot be shown to have been read' {
            # Every IIS application has a root virtual directory. A listing without one means the
            # read missed, and a missed read must not pass as "nothing inside".
            Initialize-IisDirectory @{
                $script:RootDirectories = @([pscustomobject]@{ path = '/'; physicalPath = 'D:\sites' })
            }

            { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse } |
                Should -Throw -ExpectedMessage '*Cannot read the IIS sites and applications*no root virtual directory for Web/App*'
        }
    }
}

Describe 'aud-a38d: the promotion refuses to run where it cannot see the app pools' {

    # Under PowerShell 7, WebAdministration loads through the compatibility session without its
    # IIS: drive, and the module's Test-Path IIS:\AppPools\... probes then read every pool as
    # absent. deploy.ps1 refuses at the import; the promotion carried on.

    BeforeAll {
        $promotePath = (Resolve-Path (Join-Path $PSScriptRoot '..\..\tools\promote-dev-to-prod.ps1')).Path
        $tokens = $null
        $parseErrors = $null
        $script:DriveAst = [System.Management.Automation.Language.Parser]::ParseFile($promotePath, [ref]$tokens, [ref]$parseErrors)

        function Get-DriveCommand {
            param([string]$CommandName)
            @($script:DriveAst.FindAll({
                        param($node)
                        $node -is [System.Management.Automation.Language.CommandAst]
                    }, $true) | Where-Object { $_.GetCommandName() -eq $CommandName })
        }

        # The import, and the statement after it in the same block.
        $script:Imports = @(Get-DriveCommand 'Import-Module' | Where-Object {
                $_.CommandElements.Count -ge 2 -and $_.CommandElements[1].Extent.Text -eq 'WebAdministration'
            })
        $importStatement = $script:Imports[0].Parent
        $block = $importStatement.Parent
        $script:DriveGuard = $block.Statements[$block.Statements.IndexOf($importStatement) + 1]

        # The real Write-Fail, so the lifted guard throws the way the script does - and the real
        # Write-Warn, so a guard downgraded to a warning fails these tests by not throwing,
        # rather than by a missing command.
        $helpers = $script:DriveAst.FindAll({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
            }, $true) | Where-Object Name -In 'Write-Fail', 'Write-Warn'
        foreach ($helper in $helpers) { . ([scriptblock]::Create($helper.Extent.Text)) }
    }

    It 'imports WebAdministration in the apply path, and in the dry run only to make its IIS reads (sweep item 36)' {
        $script:Imports.Count | Should -Be 2
        foreach ($import in $script:Imports) { $import.Extent.Text | Should -Be 'Import-Module WebAdministration -ErrorAction Stop' }
        # The first is the apply path's, which the drive guard below follows.
        $applyBranch = $script:Imports[0].Parent
        while ($applyBranch -and -not ($applyBranch -is [System.Management.Automation.Language.IfStatementAst])) { $applyBranch = $applyBranch.Parent }
        $applyBranch.Clauses[0].Item1.Extent.Text | Should -Be '$Apply'
        # The dry run's records why IIS cannot be read instead of refusing.
        $dryRun = $script:Imports[1].Parent.Parent
        $dryRun.Extent.Text | Should -Match 'planIisUnavailable = .the IIS: drive is unavailable'
    }

    It 'checks for the IIS: drive straight after the import, and refuses through Write-Fail' {
        $script:DriveGuard | Should -BeOfType [System.Management.Automation.Language.IfStatementAst]
        $script:DriveGuard.Clauses[0].Item1.Extent.Text | Should -Be '-not (Get-PSDrive -Name IIS -ErrorAction SilentlyContinue)'
        $script:DriveGuard.Clauses[0].Item2.Statements[0].PipelineElements[0].GetCommandName() | Should -Be 'Write-Fail'
    }

    It 'refuses in a session with no IIS: drive - which this test session is' {
        # The shipped statement, lifted from the file and run as it stands.
        Get-PSDrive -Name IIS -ErrorAction SilentlyContinue | Should -BeNullOrEmpty -Because 'the precondition: no IIS: drive here'

        { . ([scriptblock]::Create($script:DriveGuard.Extent.Text)) } |
            Should -Throw -ExpectedMessage '*IIS: drive is unavailable*Windows PowerShell 5.1*Prod was not touched*'
    }

    It 'lets the promotion carry on once a drive of that name exists' {
        $null = New-PSDrive -Name IIS -PSProvider FileSystem -Root $TestDrive
        try {
            { . ([scriptblock]::Create($script:DriveGuard.Extent.Text)) } | Should -Not -Throw
        } finally {
            Remove-PSDrive -Name IIS -ErrorAction SilentlyContinue
        }
    }

    It 'refuses before the backup, the mirror and the stop' {
        $guardEnd = $script:DriveGuard.Extent.EndOffset
        foreach ($name in 'Invoke-RobocopyChecked', 'Backup-SqliteConfigDb', 'Stop-AppPoolChecked') {
            $calls = @(Get-DriveCommand $name)
            $calls.Count | Should -BeGreaterThan 0 -Because "$name is called"
            foreach ($call in $calls) {
                $call.Extent.StartOffset | Should -BeGreaterThan $guardEnd -Because "line $($call.Extent.StartLineNumber) ($name) must come after the drive check"
            }
        }
    }
}

Describe 'cdt-46: one folder however the filesystem spells it - an 8.3 short name, a junction' {

    # ConvertTo-ComparablePhysicalPath normalises a spelling; it cannot know that a short name and a
    # long one, or a junction and its target, are one folder. Test-SamePhysicalFolder and
    # Assert-AppPoolServesPath also compare the final path the filesystem resolves both to, when both
    # exist; a spelling that does not resolve is still not taken as the same folder. Real folders and
    # junctions under the temp folder; nothing in IIS.

    BeforeAll {
        $script:Cdt46Root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt46_' + [guid]::NewGuid().ToString('N'))
        $script:Cdt46Folder = Join-Path $script:Cdt46Root 'Publish Folder With A Long Name'
        $script:Cdt46Sibling = Join-Path $script:Cdt46Root 'Publish Folder With A Long Name Too'
        $script:Cdt46Outside = Join-Path $script:Cdt46Root 'Reports Kept Elsewhere'
        New-Item -ItemType Directory -Path $script:Cdt46Folder, $script:Cdt46Sibling, $script:Cdt46Outside, (Join-Path $script:Cdt46Folder 'reports') -Force | Out-Null
        # Junctions: one to the folder; one inside the folder that leads out of it; one elsewhere that
        # leads into the folder's reports.
        $script:Cdt46Link = Join-Path $script:Cdt46Root 'link'
        $script:Cdt46OutLink = Join-Path $script:Cdt46Folder 'outlink'
        $script:Cdt46InLink = Join-Path $script:Cdt46Root 'inlink'
        foreach ($pair in @(@($script:Cdt46Link, $script:Cdt46Folder), @($script:Cdt46OutLink, $script:Cdt46Outside), @($script:Cdt46InLink, (Join-Path $script:Cdt46Folder 'reports')))) {
            $null = cmd /c "mklink /J `"$($pair[0])`" `"$($pair[1])`""
            if (-not (Test-Path -LiteralPath $pair[0])) { throw "could not create the junction fixture $($pair[0])" }
        }
        # An 8.3 spelling of a folder that exists (cdt-50: found without a skip path), in order: the
        # fixture folder's own, when its volume generates short names; one set on it with fsutil, where
        # the volume allows short names but did not make one (that needs elevation; a refusal just falls
        # through); Program Files', which most Windows hosts have. The source is kept for the messages,
        # and so is why each one gave nothing, so that a host with none fails the test that needs one
        # and names the cause (cdt-56).
        $shortOf = { param([string]$Path) (cmd /c "for %I in (`"$Path`") do @echo %~sI").Trim() }
        $script:Cdt46ShortTried = New-Object System.Collections.Generic.List[string]
        $script:Cdt46Long = $script:Cdt46Folder
        $script:Cdt46Short = & $shortOf $script:Cdt46Folder
        $script:Cdt46ShortSource = 'the fixture folder''s own short name'
        if ($script:Cdt46Short -eq $script:Cdt46Long) {
            $script:Cdt46ShortTried.Add("the fixture folder '$($script:Cdt46Folder)' has no short name: its volume made none")
            $fsutil = @(cmd /c "fsutil file setshortname `"$($script:Cdt46Folder)`" CDT46L~1 2>&1")
            $fsutilExit = $LASTEXITCODE
            $script:Cdt46Short = & $shortOf $script:Cdt46Folder
            $script:Cdt46ShortSource = 'a short name set on the fixture folder with fsutil'
            if ($script:Cdt46Short -eq $script:Cdt46Long) {
                $script:Cdt46ShortTried.Add("fsutil file setshortname on it exited $fsutilExit and set none: $((($fsutil | ForEach-Object { "$_".Trim() }) -join ' ').Trim())")
            }
        }
        if ($script:Cdt46Short -eq $script:Cdt46Long) {
            $script:Cdt46Long = $env:ProgramFiles
            $script:Cdt46Short = & $shortOf $env:ProgramFiles
            $script:Cdt46ShortSource = 'Program Files'' short name'
            if ($script:Cdt46Short -eq $script:Cdt46Long) {
                $script:Cdt46ShortTried.Add("Program Files ('$($env:ProgramFiles)') has no short name")
            }
        }
        $script:Cdt46HasShortName = ($script:Cdt46Short -ne $script:Cdt46Long)
        if (-not $script:Cdt46HasShortName) { $script:Cdt46ShortSource = 'none: ' + ($script:Cdt46ShortTried -join '; ') }

        function Get-IisEntry {
            param([string]$Location, [string]$ApplicationPool, [string]$PhysicalPath)
            [pscustomobject]@{ Location = $Location; ApplicationPool = $ApplicationPool; PhysicalPath = $PhysicalPath }
        }
    }

    AfterAll {
        # The junctions first, on their own, so nothing follows them into their targets.
        foreach ($junction in @($script:Cdt46OutLink, $script:Cdt46InLink, $script:Cdt46Link)) {
            if (Test-Path -LiteralPath $junction) { [System.IO.Directory]::Delete($junction) }
        }
        Remove-Item -LiteralPath $script:Cdt46Root -Recurse -Force -ErrorAction SilentlyContinue
    }

    It 'takes an 8.3 short spelling for the folder it names, and never a short-looking spelling that is not on disk (cdt-50: no skip path)' {
        # On every host: [System.IO.Path]::GetFullPath does not check that a path exists, and expands a
        # short component only when it names one on disk. So a short-looking spelling that is not there
        # stays as written, and is not taken for a long folder - the comparison fails closed.
        $syntheticShort = 'Z:\CDT50X~1\APP'
        $syntheticLong = 'Z:\CDT50 Not Here\APP'
        (ConvertTo-ComparablePhysicalPath $syntheticShort) | Should -BeExactly $syntheticShort -Because 'a short component that names nothing on disk is not expanded'
        Test-SamePhysicalFolder -Path $syntheticShort -Other $syntheticLong | Should -BeFalse -Because 'a spelling that cannot be resolved on disk is not taken as the same folder'

        # A real short spelling - see BeforeAll for where it came from - is taken for its folder.
        # GetFullPath already expands the short name of a folder that exists, under .NET Framework and
        # .NET alike (probed for cdt-46), so this pins that the comparison keeps taking it, whichever half
        # of it does the work. A host that gives none fails here and names why: these lines used to sit
        # under an if on that, so such a host passed the suite on the synthetic case alone (cdt-56).
        $script:Cdt46HasShortName | Should -BeTrue -Because "a real 8.3 spelling is needed to show that one is taken for its folder, and this host gave none ($($script:Cdt46ShortSource))"
        Test-SamePhysicalFolder -Path $script:Cdt46Short -Other $script:Cdt46Long | Should -BeTrue -Because "'$($script:Cdt46Short)' ($($script:Cdt46ShortSource)) is '$($script:Cdt46Long)'"
        Test-SamePhysicalFolder -Path $script:Cdt46Long -Other $script:Cdt46Short | Should -BeTrue
        $served = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath $script:Cdt46Long -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath $script:Cdt46Short
            })
        $served.Count | Should -Be 1 -Because "a node IIS spells with the short name ($($script:Cdt46ShortSource)) serves the folder"
    }

    It 'takes a junction for the folder it points at, but not a sibling, and not a spelling that does not exist' {
        Test-SamePhysicalFolder -Path $script:Cdt46Link -Other $script:Cdt46Folder | Should -BeTrue -Because 'a junction and its target are one folder'
        Test-SamePhysicalFolder -Path "$($script:Cdt46Link)\" -Other $script:Cdt46Folder.ToUpperInvariant() | Should -BeTrue -Because 'whatever the separators and the case'
        Test-SamePhysicalFolder -Path $script:Cdt46Link -Other $script:Cdt46Sibling | Should -BeFalse -Because 'a sibling whose name starts with the folder''s is another folder'
        Test-SamePhysicalFolder -Path (Join-Path $script:Cdt46Root 'missing') -Other $script:Cdt46Folder | Should -BeFalse -Because 'a spelling that does not resolve is not taken as the same folder'
        Test-SamePhysicalFolder -Path 'Z:\cdt46\missing\' -Other 'z:/CDT46/missing' | Should -BeTrue -Because 'two spellings that do not exist still compare lexically, as before'
    }

    It 'holds a node IIS spells through a junction to the named pool (Assert-AppPoolServesPath)' {
        $served = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath $script:Cdt46Folder -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath $script:Cdt46Link
            })
        $served.Count | Should -Be 1 -Because 'the node at the junction serves the folder'
        {
            Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath $script:Cdt46Folder -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath $script:Cdt46Folder
                Get-IisEntry -Location 'Other/Copy' -ApplicationPool 'OtherPool' -PhysicalPath $script:Cdt46Link
            }
        } | Should -Throw -ExpectedMessage "*served by an app pool other than 'ProdPool': Other/Copy runs under 'OtherPool'*" -Because 'a node serving the folder''s files through a junction under another pool would keep serving them while they are replaced'
    }

    It 'keeps a node rooted inside the folder nested though its junction leads out, and counts one whose files reach in through a junction' {
        # The union of the two forms: inside by its lexical path stays inside; inside by its final path is inside too.
        {
            Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath $script:Cdt46Folder -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath $script:Cdt46Folder
                Get-IisEntry -Location 'Web/App/out' -ApplicationPool 'ProdPool' -PhysicalPath $script:Cdt46OutLink
            }
        } | Should -Throw -ExpectedMessage '*IIS serves content from inside*Web/App/out*' -Because 'the node is rooted inside the folder the mirror replaces, wherever its junction leads'
        {
            Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath $script:Cdt46Folder -NestedNodes Refuse -ApplicationsProbe {
                Get-IisEntry -Location 'Web/App' -ApplicationPool 'ProdPool' -PhysicalPath $script:Cdt46Folder
                Get-IisEntry -Location 'Other/Reports' -ApplicationPool 'ProdPool' -PhysicalPath $script:Cdt46InLink
            }
        } | Should -Throw -ExpectedMessage '*IIS serves content from inside*Other/Reports*' -Because 'its files are the folder''s reports, which the mirror replaces'
    }
}

Describe 'cdt-54: Get-AppPoolOtherApplication lists what else a stop of the pool takes down' {

    # Stopping a pool stops every application it serves, and deploy.ps1's checks before its stop looked
    # only at the instance being deployed. Driven through -ApplicationsProbe, with one case against a
    # real folder and a junction to it, and the default probe through in-module stand-ins.

    BeforeAll {
        function Get-PoolNode {
            param([string]$Location, [string]$ApplicationPool, [string]$PhysicalPath)
            [pscustomobject]@{ Location = $Location; ApplicationPool = $ApplicationPool; PhysicalPath = $PhysicalPath }
        }
    }

    It 'lists the pool''s applications elsewhere, one with no folder among them, and nothing of another pool' {
        $others = @(Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath 'D:\sites\App' -ApplicationsProbe {
                Get-PoolNode -Location 'Web/' -ApplicationPool 'SitePool' -PhysicalPath 'D:\sites'
                Get-PoolNode -Location 'Web/App' -ApplicationPool 'ExamplePool' -PhysicalPath 'D:\sites\App'
                Get-PoolNode -Location 'Web/Reports' -ApplicationPool 'examplepool' -PhysicalPath 'D:\sites\Reports'
                Get-PoolNode -Location 'Other/' -ApplicationPool 'ExamplePool' -PhysicalPath ''
                Get-PoolNode -Location 'Web/AppOther' -ApplicationPool 'ExamplePool' -PhysicalPath 'D:\sites\AppOther'
                Get-PoolNode -Location 'Web/Billing' -ApplicationPool 'BillingPool' -PhysicalPath 'D:\sites\Billing'
            })
        ($others | ForEach-Object Location) -join ',' | Should -BeExactly 'Web/Reports,Other/,Web/AppOther' -Because 'pool names match case-insensitively, a folder that only starts with the instance''s is elsewhere, and an application with no folder is listed rather than assumed to be the instance'
    }

    It 'leaves out the instance itself, however IIS spells its folder, and anything inside it' {
        $env:CDT54_ROOT = 'D:\sites'
        try {
            $others = @(Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath 'D:\sites\App' -ApplicationsProbe {
                    Get-PoolNode -Location 'Web/App' -ApplicationPool 'ExamplePool' -PhysicalPath 'd:\SITES\app\'
                    Get-PoolNode -Location 'Web2/App' -ApplicationPool 'ExamplePool' -PhysicalPath '%CDT54_ROOT%\App'
                    Get-PoolNode -Location 'Web3/App' -ApplicationPool 'ExamplePool' -PhysicalPath 'D:/sites/App'
                    Get-PoolNode -Location 'Web/App/api' -ApplicationPool 'ExamplePool' -PhysicalPath 'D:\sites\App\api'
                })
        } finally {
            Remove-Item Env:\CDT54_ROOT -ErrorAction SilentlyContinue
        }
        $others.Count | Should -Be 0 -Because 'the folder''s own nodes are the instance being deployed, and a node inside it is refused before the stop'
    }

    It 'takes a junction to the instance''s folder for the instance, and lists a sibling (real files)' {
        $script:Cdt54Root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt54_' + [guid]::NewGuid().ToString('N'))
        $script:Cdt54Folder = Join-Path $script:Cdt54Root 'Publish Folder'
        $script:Cdt54Sibling = Join-Path $script:Cdt54Root 'Another Publish Folder'
        $script:Cdt54Link = Join-Path $script:Cdt54Root 'link'
        try {
            New-Item -ItemType Directory -Path $script:Cdt54Folder, $script:Cdt54Sibling -Force | Out-Null
            $null = cmd /c "mklink /J `"$script:Cdt54Link`" `"$script:Cdt54Folder`""
            Test-Path -LiteralPath $script:Cdt54Link | Should -BeTrue -Because 'the junction fixture exists'

            $others = @(Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath $script:Cdt54Folder -ApplicationsProbe {
                    Get-PoolNode -Location 'Web/App' -ApplicationPool 'ExamplePool' -PhysicalPath $script:Cdt54Link
                    Get-PoolNode -Location 'Web/Copy' -ApplicationPool 'ExamplePool' -PhysicalPath $script:Cdt54Sibling
                })
            ($others | ForEach-Object Location) -join ',' | Should -BeExactly 'Web/Copy' -Because 'IIS at the junction is the instance''s folder; a sibling is another application'
        } finally {
            if (Test-Path -LiteralPath $script:Cdt54Link) { [System.IO.Directory]::Delete($script:Cdt54Link) }
            Remove-Item -LiteralPath $script:Cdt54Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'with -IncludeNested, lists the pool''s applications inside the folder and leaves out only the instance itself, however IIS spells it (cdt-60)' {
        # cdt-60. The cutover's serving check allows a node rooted inside the instance's folder under the same pool, and its
        # stop takes that node down; the rule above, which leaves out everything at or inside the folder, never named it.
        $env:CDT54_ROOT = 'D:\sites'
        try {
            $probe = {
                Get-PoolNode -Location 'Web/App' -ApplicationPool 'ExamplePool' -PhysicalPath 'd:\SITES\app\'
                Get-PoolNode -Location 'Web2/App' -ApplicationPool 'ExamplePool' -PhysicalPath '%CDT54_ROOT%\App'
                Get-PoolNode -Location 'Web3/App' -ApplicationPool 'ExamplePool' -PhysicalPath 'D:/sites/App'
                Get-PoolNode -Location 'Web/App/api' -ApplicationPool 'ExamplePool' -PhysicalPath 'D:\sites\App\api'
                Get-PoolNode -Location 'Web/App/Reports' -ApplicationPool 'examplepool' -PhysicalPath 'D:\sites\App\Reports\'
                Get-PoolNode -Location 'Web/App/Other' -ApplicationPool 'OtherPool' -PhysicalPath 'D:\sites\App\Other'
                Get-PoolNode -Location 'Web/AppOther' -ApplicationPool 'ExamplePool' -PhysicalPath 'D:\sites\AppOther'
            }
            $nested = @(Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath 'D:\sites\App' -IncludeNested -ApplicationsProbe $probe)
            $default = @(Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath 'D:\sites\App' -ApplicationsProbe $probe)
        } finally {
            Remove-Item Env:\CDT54_ROOT -ErrorAction SilentlyContinue
        }
        ($nested | ForEach-Object Location) -join ',' | Should -BeExactly 'Web/App/api,Web/App/Reports,Web/AppOther' -Because 'the nodes at the folder, however spelled, are the instance; the pool''s nodes inside it stop with it; another pool''s node does not'
        ($default | ForEach-Object Location) -join ',' | Should -BeExactly 'Web/AppOther' -Because 'without the switch the rule is unchanged for the callers that refuse a nested node'
    }

    It 'with -IncludeNested, takes a junction to the folder for the instance and lists a real folder inside it (cdt-60, real files)' {
        $script:Cdt60Root = Join-Path ([System.IO.Path]::GetTempPath()) ('cdt60_' + [guid]::NewGuid().ToString('N'))
        $script:Cdt60Folder = Join-Path $script:Cdt60Root 'Publish Folder'
        $script:Cdt60Inside = Join-Path $script:Cdt60Folder 'Reports'
        $script:Cdt60Link = Join-Path $script:Cdt60Root 'link'
        try {
            New-Item -ItemType Directory -Path $script:Cdt60Inside -Force | Out-Null
            $null = cmd /c "mklink /J `"$script:Cdt60Link`" `"$script:Cdt60Folder`""
            Test-Path -LiteralPath $script:Cdt60Link | Should -BeTrue -Because 'the junction fixture exists'

            $others = @(Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath $script:Cdt60Folder -IncludeNested -ApplicationsProbe {
                    Get-PoolNode -Location 'Web/App' -ApplicationPool 'ExamplePool' -PhysicalPath $script:Cdt60Link
                    Get-PoolNode -Location 'Web/App/Reports' -ApplicationPool 'ExamplePool' -PhysicalPath $script:Cdt60Inside
                })
            ($others | ForEach-Object Location) -join ',' | Should -BeExactly 'Web/App/Reports' -Because 'IIS at the junction is the instance''s folder; the folder inside it is another application'
        } finally {
            if (Test-Path -LiteralPath $script:Cdt60Link) { [System.IO.Directory]::Delete($script:Cdt60Link) }
            Remove-Item -LiteralPath $script:Cdt60Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It 'throws, naming the pool and the folder, when IIS cannot be read' {
        { Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath 'D:\sites\App' -ApplicationsProbe { throw 'Access is denied' } } |
            Should -Throw -ExpectedMessage "Cannot read the IIS sites and applications, so the applications app pool 'ExamplePool' serves besides the one at 'D:\sites\App' cannot be listed: Access is denied"
    }

    Context 'the default probe' {

        # Stand-ins answer as WebAdministration's cmdlets do, in the module's own scope, where the
        # default probe resolves commands first; removed again after this block.

        BeforeAll {
            InModuleScope AppPoolControl {
                function script:Get-Website {
                    [pscustomobject]@{ name = 'Web'; applicationPool = 'ExamplePool'; physicalPath = 'D:\sites' }
                    [pscustomobject]@{ name = 'Other'; applicationPool = 'OtherPool'; physicalPath = 'D:\other' }
                }
                function script:Get-WebApplication {
                    param([string]$Site)
                    if ($Site -eq 'Web') {
                        [pscustomobject]@{ path = '/App'; applicationPool = 'ExamplePool'; PhysicalPath = 'D:\apps\App' }
                        [pscustomobject]@{ path = '/Reports'; applicationPool = 'ExamplePool'; PhysicalPath = 'D:\apps\Reports' }
                    }
                    if ($Site -eq 'Other') {
                        [pscustomobject]@{ path = '/Tools'; applicationPool = 'ExamplePool'; PhysicalPath = 'D:\other\Tools' }
                    }
                }
                function script:Get-WebConfiguration { throw 'the default probe read virtual directories' }
            }
        }

        AfterAll {
            InModuleScope AppPoolControl {
                Remove-Item -Path 'function:Get-Website', 'function:Get-WebApplication', 'function:Get-WebConfiguration' -ErrorAction SilentlyContinue
            }
        }

        It 'reads every site root and application, and no virtual directory' {
            $others = @(Get-AppPoolOtherApplication -Name 'ExamplePool' -PhysicalPath 'D:\apps\App')
            ($others | ForEach-Object { "$($_.Location)|$($_.PhysicalPath)" }) -join ',' |
                Should -BeExactly 'Web/|D:\sites,Web/Reports|D:\apps\Reports,Other/Tools|D:\other\Tools' -Because 'a site root is an application too, an application of another site under the pool is listed, and the instance and the other pool''s site are not'
        }
    }
}

Describe 'sweep item 34: an unreadable IIS node refuses only when it could reach the folder' {

    # The serving-pool check read every site, application and virtual directory on the server and
    # refused on any oddity anywhere: another team's application with a missing root virtual directory,
    # a site name holding both quote characters, or one read error refused every deploy, promotion and
    # install stop. Now a node that cannot be read refuses only when its own path is at, inside or
    # above the folder, or cannot be placed, or it runs under the named pool; any other is a warning.
    # Driven through the default probe with stand-ins for the three IIS reads, several sites at once.
    #
    # rev-f2: a node whose applications or virtual directories could not be read refuses wherever its
    # own path is - one of them could point into the folder. The warning stays only for a node a probe
    # reports with every path it holds read (PathsRead = $true); the default probe reports none.

    BeforeAll {
        InModuleScope AppPoolControl {
            function script:Get-Website { $script:S34Sites }
            function script:Get-WebApplication {
                [CmdletBinding()]
                param([string]$Site)
                if ($script:S34AppErrors.ContainsKey($Site)) { throw $script:S34AppErrors[$Site] }
                if ($script:S34Apps.ContainsKey($Site)) { $script:S34Apps[$Site] }
            }
            function script:Get-WebConfiguration {
                [CmdletBinding()]
                param([string]$PSPath, [string]$Filter)
                $null = $PSPath
                if ($script:S34DirErrors.ContainsKey($Filter)) { Write-Error $script:S34DirErrors[$Filter] }
                if ($script:S34Dirs.ContainsKey($Filter)) { $script:S34Dirs[$Filter] }
            }
        }

        function Get-S34Site { param([string]$Name, [string]$Pool, [string]$Path) [pscustomobject]@{ name = $Name; applicationPool = $Pool; physicalPath = $Path } }
        function Get-S34App { param([string]$Path, [string]$Pool, [string]$Physical) [pscustomobject]@{ path = $Path; applicationPool = $Pool; PhysicalPath = $Physical } }
        function Get-S34DirFilter { param([string]$Site, [string]$App) "/system.applicationHost/sites/site[@name='$Site']/application[@path='$App']/virtualDirectory" }
        function Get-S34Root { param([string]$Physical) [pscustomobject]@{ path = '/'; physicalPath = $Physical } }

        # The instance: site Web at D:\sites, application /App at D:\sites\App under ProdPool. Each
        # case adds other sites to it.
        function Initialize-S34Server {
            param([object[]]$Sites, [hashtable]$Apps = @{}, [hashtable]$Dirs = @{}, [hashtable]$AppErrors = @{}, [hashtable]$DirErrors = @{})
            $allApps = @{ 'Web' = @(Get-S34App -Path '/App' -Pool 'ProdPool' -Physical 'D:\sites\App') }
            foreach ($k in $Apps.Keys) { $allApps[$k] = $Apps[$k] }
            $allDirs = @{ (Get-S34DirFilter 'Web' '/') = @(Get-S34Root 'D:\sites'); (Get-S34DirFilter 'Web' '/App') = @(Get-S34Root 'D:\sites\App') }
            foreach ($k in $Dirs.Keys) { $allDirs[$k] = $Dirs[$k] }
            $allSites = @(Get-S34Site -Name 'Web' -Pool 'SitePool' -Path 'D:\sites') + @($Sites)
            InModuleScope AppPoolControl -Parameters @{ S = $allSites; A = $allApps; D = $allDirs; AE = $AppErrors; DE = $DirErrors } {
                param($S, $A, $D, $AE, $DE)
                $script:S34Sites = $S
                $script:S34Apps = $A
                $script:S34Dirs = $D
                $script:S34AppErrors = $AE
                $script:S34DirErrors = $DE
            }
        }

        function Invoke-S34Check {
            $warnings = $null
            $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -WarningVariable warnings 3>$null)
            [pscustomobject]@{ Result = $result; Warnings = @($warnings) }
        }
    }

    AfterAll {
        InModuleScope AppPoolControl {
            Remove-Item -Path 'function:Get-Website', 'function:Get-WebApplication', 'function:Get-WebConfiguration' -ErrorAction SilentlyContinue
            Remove-Variable -Name S34Sites, S34Apps, S34Dirs, S34AppErrors, S34DirErrors -Scope Script -ErrorAction SilentlyContinue
        }
    }

    It 'rev-f2: refuses, naming it, when an application elsewhere has no root virtual directory: its others were not read' {
        Initialize-S34Server -Sites @(Get-S34Site -Name 'Other' -Pool 'OtherPool' -Path 'D:\other') -Apps @{ 'Other' = @(Get-S34App -Path '/Tools' -Pool 'OtherPool' -Physical 'D:\other\Tools') } -Dirs @{ (Get-S34DirFilter 'Other' '/') = @(Get-S34Root 'D:\other') }
        { Invoke-S34Check } | Should -Throw -ExpectedMessage "*Cannot read the IIS sites and applications that could serve 'D:\sites\App'*Other/Tools at 'D:\other\Tools' under 'OtherPool': its virtual directories cannot be read: IIS listed no root virtual directory for Other/Tools*(what was not read could point into 'D:\sites\App', under any pool)*"
    }

    It 'rev-f2: refuses when a site elsewhere has a name holding both quote characters: its virtual directories cannot be read' {
        Initialize-S34Server -Sites @(Get-S34Site -Name "Bob's `"Web`"" -Pool 'OtherPool' -Path 'D:\other')
        { Invoke-S34Check } | Should -Throw -ExpectedMessage '*Cannot read the IIS sites and applications that could serve*holds both quote characters*'
    }

    It 'rev-f2: refuses when the applications of a site elsewhere cannot be listed: one could be at the folder' {
        Initialize-S34Server -Sites @(Get-S34Site -Name 'Other' -Pool 'OtherPool' -Path 'D:\other') -AppErrors @{ 'Other' = 'Access denied' }
        { Invoke-S34Check } | Should -Throw -ExpectedMessage "*Cannot read the IIS sites and applications that could serve*Other/ at 'D:\other' under 'OtherPool': its applications cannot be read: Access denied*"
    }

    It 'rev-f2: refuses when the virtual-directory read of an application elsewhere fails (THE FINDING)' {
        # Other/Tools lives at D:\other\Tools under another pool; one of its virtual directories could
        # be D:\sites\App\assets, and the read that would say so failed.
        Initialize-S34Server -Sites @(Get-S34Site -Name 'Other' -Pool 'OtherPool' -Path 'D:\other') -Apps @{ 'Other' = @(Get-S34App -Path '/Tools' -Pool 'OtherPool' -Physical 'D:\other\Tools') } `
            -Dirs @{ (Get-S34DirFilter 'Other' '/') = @(Get-S34Root 'D:\other') } -DirErrors @{ (Get-S34DirFilter 'Other' '/Tools') = 'The configuration section cannot be read' }
        { Invoke-S34Check } | Should -Throw -ExpectedMessage "*Cannot read the IIS sites and applications that could serve 'D:\sites\App'*Other/Tools at 'D:\other\Tools' under 'OtherPool': its virtual directories cannot be read: The configuration section cannot be read*"
    }

    It 'rev-f2: an odd node elsewhere whose paths were all read still only warns' {
        $probe = {
            [pscustomobject]@{ Location = 'Web/App'; ApplicationPool = 'ProdPool'; PhysicalPath = 'D:\sites\App' }
            [pscustomobject]@{ Location = 'Other/'; ApplicationPool = 'OtherPool'; PhysicalPath = 'D:\other'; Issue = 'reads oddly'; PathsRead = $true }
        }
        $warnings = $null
        $result = @(Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe $probe -WarningVariable warnings 3>$null)
        ($result | ForEach-Object Location) -join ',' | Should -BeExactly 'Web/App'
        ($warnings -join ' ') | Should -BeLike "*do not stop this run: Other/ at 'D:\other' under 'OtherPool': reads oddly.*"
    }

    It 'rev-f2: an odd node a probe does not report as fully read is taken as not read, and refuses' {
        $probe = {
            [pscustomobject]@{ Location = 'Web/App'; ApplicationPool = 'ProdPool'; PhysicalPath = 'D:\sites\App' }
            [pscustomobject]@{ Location = 'Other/'; ApplicationPool = 'OtherPool'; PhysicalPath = 'D:\other'; Issue = 'reads oddly' }
        }
        { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe $probe 3>$null } |
            Should -Throw -ExpectedMessage "*Other/ at 'D:\other' under 'OtherPool': reads oddly (what was not read could point*"
    }

    It 'rev-f2: a fully read application elsewhere is neither a warning nor a refusal' {
        Initialize-S34Server -Sites @(Get-S34Site -Name 'Other' -Pool 'OtherPool' -Path 'D:\other') -Apps @{ 'Other' = @(Get-S34App -Path '/Tools' -Pool 'OtherPool' -Physical 'D:\other\Tools') } `
            -Dirs @{ (Get-S34DirFilter 'Other' '/') = @(Get-S34Root 'D:\other'); (Get-S34DirFilter 'Other' '/Tools') = @(Get-S34Root 'D:\other\Tools') }
        $run = Invoke-S34Check
        ($run.Result | ForEach-Object Location) -join ',' | Should -BeExactly 'Web/App'
        $run.Warnings.Count | Should -Be 0
    }

    It 'refuses when the unreadable node runs under the named pool, wherever its files are' {
        Initialize-S34Server -Sites @(Get-S34Site -Name 'Other' -Pool 'OtherPool' -Path 'D:\other') -Apps @{ 'Other' = @(Get-S34App -Path '/Jobs' -Pool 'ProdPool' -Physical 'D:\other\Jobs') } -Dirs @{ (Get-S34DirFilter 'Other' '/') = @(Get-S34Root 'D:\other') }
        { Invoke-S34Check } | Should -Throw -ExpectedMessage "*Cannot read the IIS sites and applications that could serve 'D:\sites\App'*Other/Jobs at 'D:\other\Jobs' under 'ProdPool'*"
    }

    It 'refuses when the unreadable node is above the folder' {
        Initialize-S34Server -Sites @() -DirErrors @{ (Get-S34DirFilter 'Web' '/') = 'The configuration section cannot be read' }
        { Invoke-S34Check } | Should -Throw -ExpectedMessage "*Cannot read the IIS sites and applications that could serve*Web/ at 'D:\sites' under 'SitePool'*cannot be read*"
    }

    It 'refuses when the unreadable node is inside the folder' {
        Initialize-S34Server -Sites @(Get-S34Site -Name 'Other' -Pool 'OtherPool' -Path 'D:\sites\App\nested') -AppErrors @{ 'Other' = 'Access denied' }
        { Invoke-S34Check } | Should -Throw -ExpectedMessage "*Other/ at 'D:\sites\App\nested'*Access denied*"
    }

    It 'refuses when the unreadable node has no path that can be placed' {
        # A site object missing its physicalPath: strict mode throws reading it, and nothing says where it is.
        Initialize-S34Server -Sites @([pscustomobject]@{ name = 'Odd'; applicationPool = 'OtherPool' })
        { Invoke-S34Check } | Should -Throw -ExpectedMessage '*Odd/*the site itself cannot be read*'
    }

    It 'cdt-61 holds: another application at the folder under another pool still refuses, with an odd node elsewhere that only warns' {
        # rev-f2: the default probe no longer yields a node that only warns, so the odd node comes from a probe.
        $probe = {
            [pscustomobject]@{ Location = 'Web/App'; ApplicationPool = 'ProdPool'; PhysicalPath = 'D:\sites\App' }
            [pscustomobject]@{ Location = 'Twin/Copy'; ApplicationPool = 'TwinPool'; PhysicalPath = 'D:\sites\App' }
            [pscustomobject]@{ Location = 'Other/'; ApplicationPool = 'OtherPool'; PhysicalPath = 'D:\other'; Issue = 'reads oddly'; PathsRead = $true }
        }
        { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe $probe 3>$null } |
            Should -Throw -ExpectedMessage "*served by an app pool other than 'ProdPool'*Twin/Copy runs under 'TwinPool'*"
    }

    It 'still refuses when the site list itself cannot be read: then nothing can be placed' {
        { Assert-AppPoolServesPath -Name 'ProdPool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse -ApplicationsProbe { throw 'IIS is not answering' } } |
            Should -Throw -ExpectedMessage '*Cannot read the IIS sites and applications*IIS is not answering*'
    }
}

Describe 'sweep item 37: the IIS reads fail closed whatever the caller''s error preference' {
    # The default probes call the real cmdlets. Stand-ins are defined in the module's own scope, where
    # the probes resolve commands first, and report an error without throwing - as a failed IIS read
    # does. Before the fix they ran under the global Continue and answered $null or nothing.
    BeforeEach { $ErrorActionPreference = 'Continue' }
    AfterEach {
        InModuleScope AppPoolControl {
            Remove-Item -Path 'function:Get-WebAppPoolState', 'function:Get-Website', 'function:Get-WebApplication' -ErrorAction SilentlyContinue
        }
    }

    It 'a state read that reports an error refuses at once, not after the timeout' {
        InModuleScope AppPoolControl {
            function script:Get-WebAppPoolState { [CmdletBinding()] param([string]$Name) Write-Error "cannot read pool $Name" }
        }
        { Stop-AppPoolVerified -Name 'Pool' -TimeoutSeconds 1 -ExistsProbe { $true } -StopAction { } -Sleep { } } |
            Should -Throw -ExpectedMessage "*Cannot read the state of app pool 'Pool'*cannot read pool Pool*"
    }

    It 'a state read that reports an error refuses the start check too' {
        InModuleScope AppPoolControl {
            function script:Get-WebAppPoolState { [CmdletBinding()] param([string]$Name) Write-Error "cannot read pool $Name" }
        }
        { Start-AppPoolVerified -Name 'Pool' -TimeoutSeconds 1 -ExistsProbe { $true } -StartAction { } -Sleep { } } |
            Should -Throw -ExpectedMessage "*Cannot read the state of app pool 'Pool'*cannot read pool Pool*"
    }

    It 'a site list that reports an error refuses the other-applications read' {
        InModuleScope AppPoolControl {
            function script:Get-Website { [CmdletBinding()] param() Write-Error 'the site list cannot be read' }
        }
        { Get-AppPoolOtherApplication -Name 'Pool' -PhysicalPath 'D:\sites\App' } |
            Should -Throw -ExpectedMessage '*Cannot read the IIS sites and applications*the site list cannot be read*'
    }

    It 'an application list that reports an error refuses the other-applications read' {
        InModuleScope AppPoolControl {
            function script:Get-Website { [pscustomobject]@{ name = 'Web'; applicationPool = 'Pool'; physicalPath = 'D:\sites' } }
            function script:Get-WebApplication { [CmdletBinding()] param([string]$Site) Write-Error "the applications of $Site cannot be read" }
        }
        { Get-AppPoolOtherApplication -Name 'Pool' -PhysicalPath 'D:\sites\App' } |
            Should -Throw -ExpectedMessage '*Cannot read the IIS sites and applications*the applications of Web cannot be read*'
    }

    It 'a site list that reports an error refuses the serving-pool check' {
        InModuleScope AppPoolControl {
            function script:Get-Website { [CmdletBinding()] param() Write-Error 'the site list cannot be read' }
        }
        { Assert-AppPoolServesPath -Name 'Pool' -PhysicalPath 'D:\sites\App' -NestedNodes Refuse } |
            Should -Throw -ExpectedMessage '*the site list cannot be read*'
    }
}

Describe 'sweep item 38: the stop waits as long as IIS lets a worker exit' {
    # The wait is measured with Get-Date. A fake clock, moved on by each poll's sleep, runs the minutes
    # in milliseconds.
    BeforeEach {
        $script:S38Clock = [datetime]'2026-11-09T00:00:00'
        $script:S38LimitReads = 0
        Mock Get-Date -ModuleName AppPoolControl { $script:S38Clock }
    }
    AfterAll { Remove-Variable -Name S38Clock, S38LimitReads, S38StopsAt, S38Limit -Scope Script -ErrorAction SilentlyContinue }

    BeforeAll {
        function Invoke-S38Stop {
            param([double]$StopsAfterSeconds, [scriptblock]$Limit = { [TimeSpan]::FromSeconds(90) }, [hashtable]$Extra = @{})
            $start = $script:S38Clock
            $script:S38StopsAt = if ($StopsAfterSeconds -ge 0) { $start.AddSeconds($StopsAfterSeconds) } else { [datetime]::MaxValue }
            $script:S38Limit = $Limit
            Stop-AppPoolVerified -Name 'Pool' -ExistsProbe { $true } -StopAction { } `
                -StateProbe { if ($script:S38Clock -ge $script:S38StopsAt) { 'Stopped' } else { 'Stopping' } } `
                -Sleep { param($Milliseconds) $script:S38Clock = $script:S38Clock.AddMilliseconds($Milliseconds) } `
                -ShutdownTimeLimitProbe { $script:S38LimitReads++; & $script:S38Limit } @Extra
        }
    }

    It 'waits past 60 seconds for a stop IIS still allows (shutdownTimeLimit 90), and returns Stopped' {
        Invoke-S38Stop -StopsAfterSeconds 85 | Should -Be 'Stopped'
        $script:S38LimitReads | Should -Be 1
    }

    It 'refuses once the limit plus the margin has passed, saying both' {
        { Invoke-S38Stop -StopsAfterSeconds -1 } | Should -Throw -ExpectedMessage "*still 'Stopping' after 120 seconds*IIS allows its worker 90 seconds to exit (the pool's processModel.shutdownTimeLimit); this waited that plus 30*"
        ($script:S38Clock - [datetime]'2026-11-09T00:00:00').TotalSeconds | Should -BeGreaterOrEqual 120
        ($script:S38Clock - [datetime]'2026-11-09T00:00:00').TotalSeconds | Should -BeLessThan 121
    }

    It 'follows a longer configured limit' {
        Invoke-S38Stop -StopsAfterSeconds 300 -Limit { [TimeSpan]::FromMinutes(5) } | Should -Be 'Stopped'
        { Invoke-S38Stop -StopsAfterSeconds -1 -Limit { '00:05:00' } } | Should -Throw -ExpectedMessage '*after 330 seconds*'
    }

    It 'takes the value of a configuration attribute' {
        { Invoke-S38Stop -StopsAfterSeconds -1 -Limit { [pscustomobject]@{ Value = [TimeSpan]::FromSeconds(200) } } } | Should -Throw -ExpectedMessage '*after 230 seconds*'
    }

    It 'uses IIS''s default of 90 seconds when the limit cannot be read' {
        { Invoke-S38Stop -StopsAfterSeconds -1 -Limit { throw 'no IIS: drive' } } | Should -Throw -ExpectedMessage "*after 120 seconds*IIS's default*"
    }

    It 'never waits less than the 60 seconds it waited before, whatever the limit' {
        { Invoke-S38Stop -StopsAfterSeconds -1 -Limit { [TimeSpan]::FromSeconds(5) } } | Should -Throw -ExpectedMessage '*after 60 seconds*'
    }

    It 'reads no limit for a pool that stops within the first 60 seconds' {
        Invoke-S38Stop -StopsAfterSeconds 10 | Should -Be 'Stopped'
        $script:S38LimitReads | Should -Be 0
    }

    It 'uses an explicit -TimeoutSeconds as given' {
        { Invoke-S38Stop -StopsAfterSeconds -1 -Extra @{ TimeoutSeconds = 5 } } | Should -Throw -ExpectedMessage '*after 5 seconds*'
        $script:S38LimitReads | Should -Be 0
    }
}

Describe 'sweep item 38: every failure of the promotion after the stop is asked for restarts prod' {
    # The promotion's stop-mirror-restart region, lifted from the script unchanged, from
    # "$promotionFailed = $false" through the verdict, and run with the stop, the copies and the start
    # stubbed.
    BeforeAll {
        $promotePath = (Resolve-Path (Join-Path $PSScriptRoot '..\..\tools\promote-dev-to-prod.ps1')).Path
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($promotePath, [ref]$null, [ref]$null)
        $statements = @($ast.EndBlock.Statements)
        $from = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -eq '$promotionFailed = $false') { $i } })[0]
        $to = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i] -is [System.Management.Automation.Language.IfStatementAst] -and $statements[$i].Clauses[0].Item1.Extent.Text -eq '$promotionFailed') { $i } })[0]
        $script:S38Region = [scriptblock]::Create((($statements[$from..$to]) | ForEach-Object { $_.Extent.Text }) -join "`n")
        foreach ($name in 'Write-Step', 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Get-RecoveryPathState', 'Test-IsLaunchFailure') {
            $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        # The script's own Invoke-RobocopyChecked, for the run in which robocopy cannot be launched.
        $realRobocopy = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-RobocopyChecked' }, $true)
        $script:S38RealRobocopyChecked = $realRobocopy.Body.GetScriptBlock()
        # The script's own Start-AppPoolChecked, for the runs that stand in only the IIS start below it.
        $realStart = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Start-AppPoolChecked' }, $true)
        $script:S38RealStartChecked = $realStart.Body.GetScriptBlock()
        $script:S38StartedAgain = "IIS reports app pool 'Prod' started again; that does not show that the application loads from prod's folder."

        function Invoke-S38Promotion {
            param(
                [string]$Stop,
                [bool]$MirrorFails = $false,
                [int]$RollbackExit = 1,
                # The rollback's robocopy throws instead of answering with an exit code.
                [bool]$RollbackThrows = $false,
                # There is no backup folder to roll back from.
                [bool]$NoBackup = $false,
                # The settings step throws after it has begun.
                [bool]$SettingsStepFails = $false,
                # No robocopy can be launched: the name resolves to a program that is not there, and
                # the script's own Invoke-RobocopyChecked runs the mirror.
                [bool]$RobocopyUnlaunchable = $false,
                # How the real Start-AppPoolVerified, with IIS stood in, answers the start: '' confirms it;
                # 'stopped': IIS refuses it and the pool stays Stopped; 'unreadable': the pool's state
                # cannot be read after the request.
                [ValidateSet('', 'stopped', 'unreadable')][string]$StartAnswer = '',
                # The script's own Start-AppPoolChecked runs; only Start-AppPoolVerified is stood in.
                [bool]$RealStart = $false,
                # Every write to the host throws.
                [bool]$HostThrows = $false
            )
            $script:S38StartAnswer = $StartAnswer
            $script:S38VerifiedStart = {
                $script:S38Events.Add('start')
                switch ($script:S38StartAnswer) {
                    'stopped' { AppPoolControl\Start-AppPoolVerified -Name 'Prod' -TimeoutSeconds 0 -ExistsProbe { $true } -StartAction { throw 'rapid-fail protection' } -StateProbe { 'Stopped' } -Sleep { } }
                    'unreadable' { AppPoolControl\Start-AppPoolVerified -Name 'Prod' -ExistsProbe { $true } -StartAction { } -StateProbe { throw 'RPC server unavailable' } -Sleep { } }
                    default { 'Started' }
                }
            }
            $script:S38Events = New-Object System.Collections.Generic.List[string]
            $script:S38StopMode = $Stop
            $script:S38MirrorFails = $MirrorFails
            $script:S38RollbackExit = $RollbackExit
            $script:S38RollbackThrows = $RollbackThrows
            $script:S38SettingsStepFails = $SettingsStepFails
            # Stand-ins, set as function items: the stop step, the copies and the start.
            Set-Item -Path function:Stop-AppPoolChecked -Value {
                switch ($script:S38StopMode) {
                    'refused' { throw 'IIS serves the folder from another pool' }
                    'timeout' { $script:prodStopRequested = $true; $script:S38Events.Add('stop'); throw "App pool 'Prod' is still 'Stopping' after 120 seconds." }
                    default { $script:prodStopRequested = $true; $script:S38Events.Add('stop') }
                }
            }
            if ($RobocopyUnlaunchable) {
                Set-Item -Path function:Invoke-RobocopyChecked -Value $script:S38RealRobocopyChecked
                # An alias is found before a function, so the script's own '& robocopy' resolves to it.
                Set-Alias -Name robocopy -Value (Join-Path $TestDrive 'no such folder\robocopy.exe') -Scope Local
            } else {
                Set-Item -Path function:Invoke-RobocopyChecked -Value { $script:S38Events.Add('mirror'); if ($script:S38MirrorFails) { throw 'robocopy failed with exit code 8' } }
            }
            Set-Item -Path function:Copy-FileChecked -Value { $script:S38Events.Add('copy settings') }
            Set-Item -Path function:Set-AppsettingsPathBase -Value { $script:S38Events.Add('pathbase'); if ($script:S38SettingsStepFails) { throw 'the settings step failed after it had begun' } }
            if ($RealStart) {
                Set-Item -Path function:Start-AppPoolChecked -Value $script:S38RealStartChecked
                Set-Item -Path function:Start-AppPoolVerified -Value $script:S38VerifiedStart
            } else {
                Set-Item -Path function:Start-AppPoolChecked -Value { $null = & $script:S38VerifiedStart }
            }
            if ($HostThrows) { Set-Item -Path function:Write-Host -Value { throw 'the host cannot be written to' } }
            Set-Item -Path function:robocopy -Value {
                $script:S38Events.Add('rollback')
                if ($script:S38RollbackThrows) { throw 'the rollback robocopy could not run' }
                $global:LASTEXITCODE = $script:S38RollbackExit
            }

            $Apply = $true; $ProdAppPoolName = 'Prod'; $CopyAppSettings = $false
            $dev = Join-Path $TestDrive 'dev'; $prod = Join-Path $TestDrive 'prod'
            $backupRootResolved = $TestDrive
            $backup = Join-Path $backupRootResolved 'backup'
            if ($NoBackup) {
                Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
            } else {
                New-Item -ItemType Directory -Path $backup -Force | Out-Null
            }
            $prodAppSettings = Join-Path $prod 'appsettings.json'; $devAppSettings = Join-Path $dev 'appsettings.json'
            $ProdPathBase = '/Prod'; $ProdPublicBaseUrl = $null; $timestamp = '20261109'
            $prodConfigDbPath = 'D:\shared\exchangeadmin.db'; $planIisUnavailable = $null
            # Set by the script before the lifted region starts; supplied here, as the script would.
            $prodDbBackup = $null; $settingsFileAtStart = $false
            $null = $Apply, $ProdAppPoolName, $CopyAppSettings, $prodAppSettings, $devAppSettings, $ProdPathBase, $ProdPublicBaseUrl, $timestamp, $prodConfigDbPath, $planIisUnavailable, $backupRootResolved, $prodDbBackup, $settingsFileAtStart
            $thrown = $null
            # As the script sets it.
            $ErrorActionPreference = 'Stop'
            try { . $script:S38Region 6>$null } catch { $thrown = $_.Exception.Message }
            [pscustomobject]@{ Events = ($script:S38Events -join ','); Thrown = $thrown }
        }
    }

    It 'a stop that times out restarts prod, rolls nothing back, and says nothing was mirrored' {
        $r = Invoke-S38Promotion -Stop 'timeout'
        $r.Events | Should -BeExactly 'stop,start' -Because 'prod was asked to stop, so the finally starts it; no mirror ran, so nothing is rolled back (aud-a38b)'
        $r.Thrown | Should -Match 'refused before anything was mirrored'
        $r.Thrown | Should -Match "still 'Stopping' after 120 seconds"
        $r.Thrown | Should -Match 'started again'
    }

    It 'a refusal before the stop starts nothing and rolls nothing back' {
        $r = Invoke-S38Promotion -Stop 'refused'
        $r.Events | Should -BeExactly '' -Because 'nothing was stopped, so nothing is started'
        $r.Thrown | Should -Match 'refused before anything was mirrored: IIS serves the folder from another pool'
    }

    It 'a failed mirror rolls back and restarts, as before' {
        $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -Match 'rolled back'
    }

    It 'a rollback robocopy that exits outside 0 to 7 - a crash''s negative code included - is not called a rollback' {
        # Only 0 to 7 are robocopy's success codes; -1073741819 is what a crashed robocopy can return.
        foreach ($exit in -1073741819, 8, 16) {
            $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true -RollbackExit $exit
            $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because "prod is always started, a rollback that exited $exit included"
            $r.Thrown | Should -Match 'automatic rollback did not complete' -Because "a rollback that exited $exit did not restore prod"
            $r.Thrown | Should -Match ([regex]::Escape("Prod's folder $(Join-Path $TestDrive 'prod') may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete."))
            $r.Thrown | Should -Match ([regex]::Escape($script:S38StartedAgain))
            $r.Thrown | Should -Match ([regex]::Escape("then make prod's folder $(Join-Path $TestDrive 'prod') match the backup folder $(Join-Path $TestDrive 'backup'), which is there, as a mirror does: copy what differs and remove the files this promotion added."))
            $r.Thrown | Should -Not -Match 'restored from backup'
            $r.Thrown | Should -Not -Match 'LEFT STOPPED'
        }
        foreach ($exit in 0, 1, 3, 7) {
            $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true -RollbackExit $exit
            $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because "a rollback that exited $exit completed, so prod is started"
            $r.Thrown | Should -Match 'failed and was rolled back' -Because "exit $exit is a robocopy success"
            $r.Thrown | Should -Not -Match 'IIS reports app pool'
        }
    }

    It 'a rollback that throws still starts prod once, and the run fails' {
        $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true -RollbackThrows $true
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -Match ([regex]::Escape('automatic rollback did not complete: the rollback robocopy could not run.'))
        $r.Thrown | Should -Match ([regex]::Escape($script:S38StartedAgain))
    }

    It 'no backup to roll back from still starts prod once, and the run fails' {
        $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true -NoBackup $true
        $r.Events | Should -BeExactly 'stop,mirror,start' -Because 'there was nothing to roll back from, and prod is still started'
        $r.Thrown | Should -Match ([regex]::Escape("There is no backup folder at $(Join-Path $TestDrive 'backup') to restore prod's files from."))
        $r.Thrown | Should -Match ([regex]::Escape($script:S38StartedAgain))
    }

    It 'a settings step that fails after it had begun rolls back and starts prod once' {
        $r = Invoke-S38Promotion -Stop 'ok' -SettingsStepFails $true
        $r.Events | Should -BeExactly 'stop,mirror,pathbase,rollback,start'
        $r.Thrown | Should -Match 'failed and was rolled back'
        $r.Thrown | Should -Match ([regex]::Escape('the settings step failed after it had begun'))
        $r = Invoke-S38Promotion -Stop 'ok' -SettingsStepFails $true -RollbackExit 8
        $r.Events | Should -BeExactly 'stop,mirror,pathbase,rollback,start' -Because 'an incomplete rollback after the settings step still starts prod'
        $r.Thrown | Should -Match 'automatic rollback did not complete'
    }

    It 'a robocopy that cannot be launched at all fails the mirror and the rollback, and still starts prod once' {
        $r = Invoke-S38Promotion -Stop 'ok' -RobocopyUnlaunchable $true
        $r.Events | Should -BeExactly 'stop,start' -Because 'neither robocopy ran, and the pool the run stopped is started'
        $r.Thrown | Should -Match 'automatic rollback did not complete: .*no such folder\\robocopy\.exe' -Because 'the rollback''s own launch failure is the reason given'
        $r.Thrown | Should -Match ([regex]::Escape("This run changed nothing in prod's folder $(Join-Path $TestDrive 'prod'): the mirror's copy could not be launched, and no rollback copy ran. Nothing needs to be copied back. $script:S38StartedAgain"))
        $r.Thrown | Should -Not -Match 'mixture|To put prod right by hand' -Because 'neither copy ran, so the folder is what it was'
        $r.Thrown | Should -Match ([regex]::Escape($script:S38StartedAgain))
    }

    It 'a host that cannot be written to neither skips the start nor changes the verdict' {
        foreach ($case in @{ MirrorFails = $true; RollbackExit = 8 }, @{ MirrorFails = $true; RollbackExit = 1 }, @{ MirrorFails = $true; RollbackExit = 8; StartAnswer = 'stopped' }, @{ MirrorFails = $true; RollbackExit = 8; StartAnswer = 'unreadable' }) {
            $quiet = Invoke-S38Promotion -Stop 'ok' -RealStart $true @case
            $r = Invoke-S38Promotion -Stop 'ok' -RealStart $true -HostThrows $true @case
            $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because 'a banner that cannot be written must not skip the IIS start request'
            $r.Thrown | Should -Not -BeNullOrEmpty
            $r.Thrown | Should -BeExactly $quiet.Thrown -Because 'the run ends with the same verdict whether or not the host can be written to'
        }
    }

    It 'a start that fails after an incomplete rollback is reported with its error, and the pool is not said started' {
        $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true -RollbackExit 8 -StartAnswer 'stopped'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -Match ([regex]::Escape("The prod app pool is also NOT running (App pool 'Prod' is 'Stopped' after 0 seconds, not Started. The start attempt reported: rapid-fail protection. The application is DOWN.) - prod is DOWN until it is started by hand."))
        $r.Thrown | Should -Not -Match 'IIS reports app pool'
        $r.Thrown | Should -Not -Match 'UNKNOWN'
        # One thrown message carries the rollback's failure, the recovery by hand and the start's error.
        $r.Thrown | Should -Match ([regex]::Escape('automatic rollback did not complete: the rollback robocopy failed with exit code 8'))
        $r.Thrown | Should -Match ([regex]::Escape("To put prod right by hand"))
        $r.Thrown | Should -Match ([regex]::Escape('rapid-fail protection'))
    }

    It 'a start whose result cannot be read is said as the pool''s state unknown, never as prod down' {
        $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true -RollbackExit 8 -StartAnswer 'unreadable'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -Match ([regex]::Escape("The prod app pool's state is also UNKNOWN: its start was asked for and could not be confirmed (Cannot read the state of app pool 'Prod', so it cannot be confirmed running: RPC server unavailable). Check it in IIS and start it if it is not running."))
        $r.Thrown | Should -Not -MatchExactly 'is DOWN|NOT running|IIS reports app pool'
        $r.Thrown | Should -Match ([regex]::Escape("To put prod right by hand, first make sure app pool 'Prod' is stopped (its files are in use while it runs), then make prod's folder"))
        $r.Thrown | Should -Match ([regex]::Escape('Start the pool again straight after.'))
    }

    It 'every hand copy the verdict asks for says to make sure the pool is stopped first, whatever the start answered' {
        foreach ($answer in '', 'stopped', 'unreadable') {
            $r = Invoke-S38Promotion -Stop 'ok' -MirrorFails $true -RollbackExit 8 -StartAnswer $answer
            $r.Thrown | Should -Match ([regex]::Escape("first make sure app pool 'Prod' is stopped (its files are in use while it runs)")) -Because "start answer '$answer'"
            $r.Thrown | Should -Match ([regex]::Escape('Start the pool again straight after.'))
        }
    }

    It 'a promotion that succeeds restarts prod and throws nothing' {
        $r = Invoke-S38Promotion -Stop 'ok'
        $r.Events | Should -BeExactly 'stop,mirror,pathbase,start'
        $r.Thrown | Should -BeNullOrEmpty
    }
}

Describe 'the promotion''s recovery from a failed copy, on real folders' {
    # The promotion from its prod backup through the verdict, lifted from the script unchanged and
    # run against folders under TestDrive: with the real robocopy.exe, the real Copy-FileChecked and,
    # unless a test stands it in, the real Set-AppsettingsPathBase. The script's own preflight
    # statement that records whether prod's appsettings.json is a file is lifted and run against the
    # same folders. Stood in: the pool stop and start, and the config-database helpers. The forward
    # mirror runs the real robocopy with the script's own arguments and can then be made to fail, as
    # a crash would. Every folder sits under a name with a space, a dollar sign and an apostrophe.
    BeforeAll {
        $promotePath = (Resolve-Path (Join-Path $PSScriptRoot '..\..\tools\promote-dev-to-prod.ps1')).Path
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($promotePath, [ref]$null, [ref]$null)
        $statements = @($ast.EndBlock.Statements)
        $from = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i].Extent.Text -like 'Invoke-RobocopyChecked -Description "Backing up prod publish folder"*') { $i } })[0]
        $to = @(for ($i = 0; $i -lt $statements.Count; $i++) { if ($statements[$i] -is [System.Management.Automation.Language.IfStatementAst] -and $statements[$i].Clauses[0].Item1.Extent.Text -eq '$promotionFailed') { $i } })[0]
        $from | Should -Not -BeNullOrEmpty
        $to | Should -BeGreaterThan $from
        $script:TRegion = [scriptblock]::Create((($statements[$from..$to]) | ForEach-Object { $_.Extent.Text }) -join "`n")
        $preflight = @($statements | Where-Object { $_ -is [System.Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -eq '$settingsFileAtStart' })
        $preflight.Count | Should -Be 1
        $script:TPreflight = [scriptblock]::Create($preflight[0].Extent.Text)
        $plan = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -eq '-not $Apply' -and $n.Extent.Text -match 'If the mirror or the settings step fails' }, $true)
        $plan | Should -Not -BeNullOrEmpty
        $script:TPlan = [scriptblock]::Create($plan.Extent.Text)
        foreach ($name in 'Write-Step', 'Write-Ok', 'Write-Warn', 'Write-Plan', 'Write-Fail', 'Copy-FileChecked', 'Get-RecoveryPathState', 'Test-IsLaunchFailure') {
            $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
            . ([scriptblock]::Create($fn.Extent.Text))
        }
        $pathBase = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Set-AppsettingsPathBase' }, $true)
        $script:TPathBaseFn = [scriptblock]::Create($pathBase.Extent.Text)
        $script:RobocopyExe = (Get-Command robocopy -CommandType Application | Select-Object -First 1).Source

        $script:TOddName = "a b`$c'd"
        # A UTF-8 byte-order mark and no trailing newline, so anything that rewrites the text instead
        # of leaving the bytes shows.
        $bom = [byte[]](0xEF, 0xBB, 0xBF)
        $script:TOriginalBytes = [byte[]]($bom + [System.Text.Encoding]::ASCII.GetBytes('{"Application":{"PathBase":"/ExchangeAdminWeb"},"v":"before the promotion"}'))
        $script:TEditBytes = [byte[]]($bom + [System.Text.Encoding]::ASCII.GetBytes('{"Application":{"PathBase":"/ExchangeAdminWeb"},"v":"an administrator removed a group"}'))
        $script:TUnparseableEdit = [byte[]]($bom + [System.Text.Encoding]::ASCII.GetBytes('{"v":"an administrator removed a group",'))
        $script:TDevBytes = [System.Text.Encoding]::ASCII.GetBytes('{"Application":{"PathBase":"/ExchangeAdminWebDev"},"v":"dev"}')
        # The same length as $TOriginalBytes, other content.
        $script:TLookAlikeBytes = [byte[]]($bom + [System.Text.Encoding]::ASCII.GetBytes('{"Application":{"PathBase":"/ExchangeAdminWeb"},"v":"dev, the same length"}'))
        $script:TEditTime = [datetime]::new(2001, 1, 1, 0, 0, 0, [System.DateTimeKind]::Utc)
        $script:TStartedAgain = " IIS reports app pool 'Prod' started again; that does not show that the application loads from prod's folder."

        function ConvertTo-TBase64 { param([byte[]]$Bytes) [Convert]::ToBase64String($Bytes) }

        function Invoke-TPromotion {
            param(
                [ValidateSet('ok', 'fails')][string]$Mirror = 'ok',
                # 'real': the script's own Set-AppsettingsPathBase. 'fails': a stand-in that records
                # what is at prod's appsettings.json and throws, having written nothing.
                [ValidateSet('real', 'fails')][string]$Step = 'real',
                # Bytes an administrator writes to prod's appsettings.json after the backup.
                [byte[]]$EditSettingsAfterBackup,
                [bool]$ConfigDb = $true,
                [bool]$NoProdSettings = $false,
                [bool]$CopyAppSettings = $false,
                # Not 0: the rollback's robocopy returns this code instead of running.
                [int]$RollbackExit = 0,
                # After the backup: prod's appsettings.json, the database backup, or the backup folder goes.
                [bool]$SettingsVanish = $false,
                [bool]$DbBackupVanish = $false,
                [bool]$NoBackupFolder = $false,
                # Files named as the database backup is, nested in both builds' trees.
                [bool]$NestedSameName = $false,
                # Once the rollback's robocopy has run, a check of this path throws: 'settings', 'dbBackup' or 'backup'.
                [string]$ProbeFails,
                # While the rollback's robocopy runs, the backup folder goes ('gone') or becomes a file ('file').
                [string]$BackupDuringRollback,
                # After the backup, a folder stands where the database backup file was.
                [bool]$DbBackupIsDir = $false,
                # The start is asked for and IIS leaves the pool stopped.
                [bool]$StartFails = $false,
                # Dev's appsettings.json has other content but the same size as prod's, and both carry
                # the same last-write time.
                [bool]$DevSettingsLookAlike = $false,
                # A copy onto prod's appsettings.json fails.
                [bool]$SettingsRestoreFails = $false,
                # A copy onto prod's appsettings.json from the backup writes other bytes than the backup's.
                [bool]$SettingsRestoreWrong = $false,
                # Once the rollback's robocopy has run, the backup's appsettings.json goes.
                [bool]$BackupSettingsVanishInRollback = $false
            )
            $root = Join-Path $TestDrive ("$script:TOddName " + [guid]::NewGuid().ToString('N'))
            $dev = Join-Path $root 'Dev'; $prod = Join-Path $root 'Prod'
            $backupRootResolved = Join-Path $root 'backups'
            $timestamp = '20261203120000'
            $backup = Join-Path $backupRootResolved "ExchangeAdminWeb.backup.$timestamp"
            $dbName = "exchangeadmin.$timestamp.db"
            foreach ($dir in $dev, $prod, $backupRootResolved, (Join-Path $root 'shared')) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            # Different sizes, so the forward mirror really replaces the file and the rollback really
            # restores it.
            Set-Content -LiteralPath (Join-Path $prod 'app.dll') -Value 'old build'
            Set-Content -LiteralPath (Join-Path $dev 'app.dll') -Value 'the new build, which is longer'
            Set-Content -LiteralPath (Join-Path $dev 'added.dll') -Value 'only in the new build'
            $prodAppSettings = Join-Path $prod 'appsettings.json'; $devAppSettings = Join-Path $dev 'appsettings.json'
            if (-not $NoProdSettings) { [System.IO.File]::WriteAllBytes($prodAppSettings, $script:TOriginalBytes) }
            [System.IO.File]::WriteAllBytes($devAppSettings, $script:TDevBytes)
            if ($DevSettingsLookAlike) {
                [System.IO.File]::WriteAllBytes($devAppSettings, $script:TLookAlikeBytes)
                foreach ($file in $prodAppSettings, $devAppSettings) { (Get-Item -LiteralPath $file).LastWriteTimeUtc = $script:TEditTime }
            }
            if ($NestedSameName) {
                foreach ($dir in (Join-Path $dev 'nested'), (Join-Path $dev 'kept'), (Join-Path $prod 'kept')) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
                Set-Content -LiteralPath (Join-Path $dev "nested\$dbName") -Value 'only in the new build'
                Set-Content -LiteralPath (Join-Path $prod "kept\$dbName") -Value 'old build'
                Set-Content -LiteralPath (Join-Path $dev "kept\$dbName") -Value 'the new build, which is longer'
            }
            $prodConfigDbPath = Join-Path $root 'shared\exchangeadmin.db'
            if ($ConfigDb) { Set-Content -LiteralPath $prodConfigDbPath -Value 'live config database' }

            $script:TEvents = New-Object System.Collections.Generic.List[string]
            $script:T = @{
                Mirror = $Mirror; Edit = $EditSettingsAfterBackup; Vanish = $SettingsVanish; DbVanish = $DbBackupVanish
                NoBackup = $NoBackupFolder; RollbackExit = $RollbackExit; RollbackRan = $false; RollbackArgs = @()
                Prod = $prod; Backup = $backup; DbName = $dbName; ProdSettings = $prodAppSettings; LiveDb = $prodConfigDbPath
                ProbePath = $null; AfterMirror = @{}; AtStep = $null; LiveDbChanged = $null
                BackupDuring = $BackupDuringRollback; DbIsDir = $DbBackupIsDir; BackupSettingsVanish = $BackupSettingsVanishInRollback
            }

            Set-Item -Path function:Invoke-RobocopyChecked -Value {
                param([string[]]$RobocopyArgs, [string]$Description)
                & $script:RobocopyExe @RobocopyArgs | Out-Null
                if ($LASTEXITCODE -lt 0 -or $LASTEXITCODE -ge 8) { throw "test robocopy failed with exit code $LASTEXITCODE during: $Description" }
                if ($Description -like 'Promoting*') {
                    $script:TEvents.Add('mirror')
                    # What the new build put in prod, read before the failure.
                    foreach ($rel in 'app.dll', "nested\$($script:T.DbName)", "kept\$($script:T.DbName)") {
                        $p = Join-Path $script:T.Prod $rel
                        $script:T.AfterMirror[$rel] = $(if (Test-Path -LiteralPath $p) { (Get-Content -LiteralPath $p -Raw).Trim() } else { $null })
                    }
                    if ($script:T.Mirror -eq 'fails') { throw "robocopy failed with exit code -1073741819 during: $Description" }
                }
            }
            # The script's own rollback statement calls robocopy by name; this answers it, with the
            # real robocopy.exe unless the rollback is to fail by exit code.
            Set-Item -Path function:robocopy -Value {
                $script:TEvents.Add('rollback')
                $script:T.RollbackArgs = @($args)
                $script:T.RollbackRan = $true
                if ($script:T.BackupDuring) {
                    Remove-Item -LiteralPath $script:T.Backup -Recurse -Force
                    if ($script:T.BackupDuring -eq 'file') { Set-Content -LiteralPath $script:T.Backup -Value 'not a folder' }
                }
                if ($script:T.RollbackExit -ne 0) { $global:LASTEXITCODE = $script:T.RollbackExit; return }
                & $script:RobocopyExe @args | Out-Null
                if ($script:T.BackupSettingsVanish) { Remove-Item -LiteralPath (Join-Path $script:T.Backup 'appsettings.json') -Force }
            }
            Set-Item -Path function:Get-ConfigStorePathSetting -Value { $null }
            Set-Item -Path function:Resolve-ConfigDbPath -Value { $script:T.LiveDb }
            Set-Item -Path function:Test-IsSqliteConfigDbPresent -Value { param([string]$DbPath) Test-Path -LiteralPath $DbPath -PathType Leaf }
            # The database here is outside prod's folder; the check that refuses one inside it is tested on its own.
            Set-Item -Path function:Get-ConfigDbMirrorRefusal -Value { $null }
            # The helper's contract: $null when there is no database, else the file it wrote into
            # -DestDir, named for the timestamp.
            Set-Item -Path function:Backup-SqliteConfigDb -Value {
                param([string]$DbPath, [string]$DestDir, [string]$Timestamp, [string]$AppPath)
                $null = $AppPath
                if (-not (Test-Path -LiteralPath $DbPath -PathType Leaf)) { return $null }
                if (-not (Test-Path -LiteralPath $DestDir)) { New-Item -ItemType Directory -Path $DestDir -Force | Out-Null }
                $file = Join-Path $DestDir "exchangeadmin.${Timestamp}.db"
                Copy-Item -LiteralPath $DbPath -Destination $file
                $file
            }
            Set-Item -Path function:Stop-AppPoolChecked -Value {
                $script:prodStopRequested = $true; $script:TEvents.Add('stop')
                $t = $script:T
                if ($t.Edit) {
                    # An administrator's edit after the backup, stamped with a fixed write time so any
                    # later write of the file shows.
                    [System.IO.File]::WriteAllBytes($t.ProdSettings, $t.Edit)
                    (Get-Item -LiteralPath $t.ProdSettings).LastWriteTimeUtc = $script:TEditTime
                }
                if ($t.Vanish) { Remove-Item -LiteralPath $t.ProdSettings -Force }
                if ($t.DbVanish -or $t.DbIsDir) { Remove-Item -LiteralPath (Join-Path $t.Backup $t.DbName) -Force }
                if ($t.DbIsDir) {
                    New-Item -ItemType Directory -Path (Join-Path $t.Backup $t.DbName) | Out-Null
                    Set-Content -LiteralPath (Join-Path $t.Backup "$($t.DbName)\inside.txt") -Value 'a file in the folder'
                }
                if ($t.NoBackup) { Remove-Item -LiteralPath $t.Backup -Recurse -Force }
                # The live config database changes after its backup, as the running instances write to it.
                if (Test-Path -LiteralPath $t.LiveDb -PathType Leaf) {
                    Set-Content -LiteralPath $t.LiveDb -Value 'live config database, changed after the backup'
                    $t.LiveDbChanged = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($t.LiveDb))
                }
            }
            if ($Step -eq 'fails') {
                Set-Item -Path function:Set-AppsettingsPathBase -Value {
                    $p = $script:T.ProdSettings
                    $script:T.AtStep = $(if (Test-Path -LiteralPath $p -PathType Leaf) { [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($p)) } else { $null })
                    throw 'the settings step failed before writing'
                }
            } else {
                . $script:TPathBaseFn
            }
            $script:T.StartFails = $StartFails
            if ($SettingsRestoreFails) {
                Set-Item -Path function:Copy-Item -Value {
                    [CmdletBinding()]
                    param([string]$LiteralPath, [string]$Destination, [switch]$Force)
                    if ($Destination -eq $script:T.ProdSettings -and $LiteralPath -like "$($script:T.Backup)*") { throw "access to $Destination is denied" }
                    Microsoft.PowerShell.Management\Copy-Item -LiteralPath $LiteralPath -Destination $Destination -Force:$Force
                }
            }
            if ($SettingsRestoreWrong) {
                Set-Item -Path function:Copy-Item -Value {
                    [CmdletBinding()]
                    param([string]$LiteralPath, [string]$Destination, [switch]$Force)
                    if ($Destination -eq $script:T.ProdSettings -and $LiteralPath -like "$($script:T.Backup)*") { Set-Content -LiteralPath $Destination -Value 'not the backup''s bytes'; return }
                    Microsoft.PowerShell.Management\Copy-Item -LiteralPath $LiteralPath -Destination $Destination -Force:$Force
                }
            }
            Set-Item -Path function:Start-AppPoolChecked -Value {
                $script:TEvents.Add('start')
                if ($script:T.StartFails) { $null = AppPoolControl\Start-AppPoolVerified -Name 'Prod' -TimeoutSeconds 0 -ExistsProbe { $true } -StartAction { } -StateProbe { 'Stopped' } -Sleep { } }
            }
            if ($ProbeFails) {
                $script:T.ProbePath = switch ($ProbeFails) { 'settings' { $prodAppSettings } 'backup' { $backup } default { Join-Path $backup $dbName } }
                Set-Item -Path function:Test-Path -Value {
                    param([string]$LiteralPath, [string]$PathType = 'Any')
                    if ($script:T.RollbackRan -and $LiteralPath -eq $script:T.ProbePath) { throw "the check of $LiteralPath failed" }
                    Microsoft.PowerShell.Management\Test-Path -LiteralPath $LiteralPath -PathType $PathType
                }
            }

            $Apply = $true; $ProdAppPoolName = 'Prod'
            $ProdPathBase = '/ExchangeAdminWeb'; $ProdPublicBaseUrl = $null; $planIisUnavailable = $null
            $null = $Apply, $ProdAppPoolName, $CopyAppSettings, $prodAppSettings, $devAppSettings, $ProdPathBase, $ProdPublicBaseUrl, $planIisUnavailable, $backup, $timestamp
            # The script's own preflight statement, against these folders.
            . $script:TPreflight
            $script:prodStopRequested = $false
            # As the script sets it.
            $ErrorActionPreference = 'Stop'
            $lines = New-Object System.Collections.Generic.List[string]
            $thrown = $null
            try {
                . $script:TRegion *>&1 | ForEach-Object { $lines.Add("$_") }
            } catch { $thrown = $_.Exception.Message }
            $script:T.ProbePath = $null
            $liveDbBytes = $(if (Test-Path -LiteralPath $prodConfigDbPath -PathType Leaf) { [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($prodConfigDbPath)) } else { $null })
            [pscustomobject]@{
                Events          = ($script:TEvents -join ',')
                Thrown          = $thrown
                Output          = ($lines -join "`n")
                Prod            = $prod
                Backup          = $backup
                Root            = $root
                ProdSettings    = $prodAppSettings
                LiveDb          = $prodConfigDbPath
                DbName          = $dbName
                DbBackup        = (Join-Path $backup $dbName)
                SettingsBytes   = $(if (Test-Path -LiteralPath $prodAppSettings -PathType Leaf) { [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($prodAppSettings)) } else { $null })
                SettingsPresent = (Test-Path -LiteralPath $prodAppSettings)
                SettingsWrittenUtc = $(if (Test-Path -LiteralPath $prodAppSettings) { (Get-Item -LiteralPath $prodAppSettings).LastWriteTimeUtc } else { $null })
                AtStep          = $script:T.AtStep
                AfterMirror     = $script:T.AfterMirror
                RollbackArgs    = $script:T.RollbackArgs
                LiveDbChanged   = $script:T.LiveDbChanged
                LiveDbBytes     = $liveDbBytes
                Binary          = (Get-Content -LiteralPath (Join-Path $prod 'app.dll') -Raw).Trim()
                Added           = (Test-Path -LiteralPath (Join-Path $prod 'added.dll'))
            }
        }

        function Get-TRolledBackVerdict {
            # The verdict of a rollback that completed, built from a run's own paths.
            param($Run, [switch]$SettingsRestored, [string]$StepError)
            $said = if ($SettingsRestored) { " Prod's settings files (appsettings*.json) were brought back from the backup too, undoing this run's copy of dev's." } else { " Prod's settings files (appsettings*.json) were left as they are." }
            if ($StepError) {
                $said += " The settings step failed on prod's own appsettings.json, $($Run.ProdSettings) ($StepError), which the rollback leaves as it is: if that file is not valid, prod will not start until it is corrected. The backup's copy, $(Join-Path $Run.Backup 'appsettings.json'), which is there, is from before this promotion."
            }
            "Promotion failed and was rolled back: prod's binaries were restored from the backup folder $($Run.Backup).$said"
        }

        function Get-TIncompleteVerdict {
            # The verdict of a rollback that did not complete, built from a run's own paths.
            param($Run, [string]$Why, [string]$DbNote, [switch]$CopySettings, [switch]$NoSettingsAtStart, [string]$SettingsNote, [string]$SettingsSaid)
            if (-not $SettingsNote) {
                $SettingsNote = if ($CopySettings) { "Include its appsettings*.json files: this run had begun to replace prod's settings with dev's." } else { "Leave out its appsettings*.json files too: this run did not change prod's, which may be newer." }
                if ($NoSettingsAtStart) { $SettingsNote += " Prod had no appsettings.json when this promotion started: remove the one this run created, $($Run.ProdSettings)." }
            }
            "Promotion failed and automatic rollback did not complete: $Why. Prod's folder $($Run.Prod) may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete. To put prod right by hand, first make sure app pool 'Prod' is stopped (its files are in use while it runs), then make prod's folder $($Run.Prod) match the backup folder $($Run.Backup), which is there, as a mirror does: copy what differs and remove the files this promotion added. Leave out its logs and config folders$DbNote. $SettingsNote Start the pool again straight after.$SettingsSaid$script:TStartedAgain"
        }

        function Get-TRestoredVerdict {
            # The verdict when the rollback's copy completed and only prod's settings file is in question.
            param($Run, [string]$Why, [string]$State, [string]$SettingsSaid)
            "Promotion failed and automatic rollback did not complete: $Why. The rollback's copy completed, so the old build was restored to prod's folder $($Run.Prod), but its appsettings.json is $State.$SettingsSaid$script:TStartedAgain"
        }

        function Get-TSettingsSaid {
            # What the verdict says of prod's appsettings.json when it is missing or could not be checked.
            param($Run, [string]$CheckError, [string]$CopySaid)
            if (-not $CopySaid) { $CopySaid = "A copy from before this promotion is at $($Run.Backup)\appsettings.json; it may be older than the last edit to prod's file." }
            $putBack = "put it back from the latest known-good production file, then recycle app pool 'Prod' if it is running, start it if it is stopped, or check its state in IIS first if that is unknown."
            if ($CheckError) {
                " Whether prod's appsettings.json, $($Run.ProdSettings), is still there could not be checked ($CheckError): verify that it is. If it is missing, $putBack $CopySaid"
            } else {
                " Prod's appsettings.json, $($Run.ProdSettings), is missing: $putBack $CopySaid"
            }
        }
        $script:TExceptMissing = "Leave out its appsettings*.json files except appsettings.json, which prod is missing: put that one back as said below. This run did not change prod's other settings files, which may be newer."
    }

    It 'no -CopyAppSettings, the mirror fails: the binaries come back, and an edit made to appsettings.json after the backup survives byte for byte, unwritten' {
        $r = Invoke-TPromotion -Mirror 'fails' -EditSettingsAfterBackup $script:TEditBytes
        $r.AfterMirror['app.dll'] | Should -BeExactly 'the new build, which is longer' -Because 'the new build reached prod before the failure, so the restore is exercised'
        $r.Binary | Should -BeExactly 'old build' -Because 'the rollback restores the binaries'
        $r.Added | Should -BeFalse -Because 'the rollback purges what only the new build has'
        $r.SettingsBytes | Should -BeExactly (ConvertTo-TBase64 $script:TEditBytes) -Because 'the promotion never changed appsettings.json, so the rollback leaves the administrator''s edit'
        $r.SettingsWrittenUtc | Should -Be $script:TEditTime -Because 'nothing wrote the file after the edit'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because 'the rollback completed, so prod is started'
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r)
    }

    It 'no -CopyAppSettings, the real settings step fails before its write: the file is untouched and prod is started' {
        $r = Invoke-TPromotion -EditSettingsAfterBackup $script:TUnparseableEdit
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Output | Should -Match 'Promotion FAILED' -Because 'the real Set-AppsettingsPathBase could not parse the file'
        $r.Output | Should -Not -Match 'Set Application:PathBase to'
        $r.SettingsBytes | Should -BeExactly (ConvertTo-TBase64 $script:TUnparseableEdit)
        $r.SettingsWrittenUtc | Should -Be $script:TEditTime
        $r.Binary | Should -BeExactly 'old build'
        $stepError = [regex]::Match($r.Output, '(?m)^  X  Promotion FAILED: (.+)$').Groups[1].Value
        $stepError | Should -Not -BeNullOrEmpty
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r -StepError $stepError) -Because 'the file the rollback leaves is the one the settings step could not read'
    }

    It 'no -CopyAppSettings, the settings step fails: the verdict carries its error and says the rollback leaves prod''s own file' {
        $r = Invoke-TPromotion -Step 'fails' -EditSettingsAfterBackup $script:TEditBytes
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because 'the pool is still started'
        $r.SettingsBytes | Should -BeExactly (ConvertTo-TBase64 $script:TEditBytes)
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r -StepError 'the settings step failed before writing')
    }

    It '-CopyAppSettings: the real copy lands dev''s file, the step fails, and prod''s settings file is the backup''s again, byte for byte' {
        $r = Invoke-TPromotion -CopyAppSettings $true -Step 'fails'
        $r.AtStep | Should -BeExactly (ConvertTo-TBase64 $script:TDevBytes) -Because 'the real Copy-FileChecked put dev''s file over prod''s before the step failed'
        $r.SettingsBytes | Should -BeExactly (ConvertTo-TBase64 $script:TOriginalBytes) -Because 'the backup''s copy, the byte-order mark and the missing trailing newline included'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r -SettingsRestored)
    }

    It '-CopyAppSettings: dev''s settings file of the same size and time as prod''s is still replaced by the backup''s, byte for byte' {
        # robocopy skips a file whose size and last-write time match, and the copy of dev's file keeps
        # dev's time, so the mirror alone would leave dev's content in prod.
        $script:TLookAlikeBytes.Length | Should -Be $script:TOriginalBytes.Length
        $r = Invoke-TPromotion -CopyAppSettings $true -Step 'fails' -DevSettingsLookAlike $true
        $r.AtStep | Should -BeExactly (ConvertTo-TBase64 $script:TLookAlikeBytes) -Because 'the real Copy-FileChecked put dev''s look-alike file over prod''s'
        $r.SettingsBytes | Should -BeExactly (ConvertTo-TBase64 $script:TOriginalBytes) -Because 'the rollback restores prod''s own settings, whatever size and time dev''s carried'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r -SettingsRestored)
    }

    It '-CopyAppSettings: a copy back of prod''s settings file that fails leaves the rollback not complete, and prod is still started' {
        $r = Invoke-TPromotion -CopyAppSettings $true -Step 'fails' -DevSettingsLookAlike $true -SettingsRestoreFails $true
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $backupSettings = Join-Path $r.Backup 'appsettings.json'
        # The mirror succeeded, so the verdict says the binaries are back and names the one file to copy by name.
        $r.Thrown | Should -BeExactly "Promotion failed and automatic rollback did not complete: access to $($r.ProdSettings) is denied. The rollback's mirror completed, so the old build was restored to prod's folder $($r.Prod), but prod's appsettings.json, $($r.ProdSettings), could not be brought back from the backup and may hold dev's settings: copy $backupSettings over it by name (a plain copy, not a mirror, which can skip it again), then recycle app pool 'Prod' if it is running, start it if it is stopped, or check its state in IIS first if that is unknown.$script:TStartedAgain"
        $r.Thrown | Should -Not -Match 'mixture|as a mirror does'
        $r.Binary | Should -BeExactly 'old build'
        $r.Output | Should -Not -Match 'Rolled back prod binaries'
    }

    It '-CopyAppSettings: a backup copy of prod''s settings file that is not there, or bytes that do not come back, leave the rollback not complete' {
        $r = Invoke-TPromotion -CopyAppSettings $true -Step 'fails' -DevSettingsLookAlike $true -BackupSettingsVanishInRollback $true
        $r.SettingsBytes | Should -BeExactly (ConvertTo-TBase64 $script:TLookAlikeBytes) -Because 'robocopy skipped the look-alike and the backup''s copy was gone, so dev''s bytes stayed'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because 'prod is still started'
        $r.Thrown | Should -Match ([regex]::Escape("automatic rollback did not complete: the backup's copy of prod's appsettings.json, $(Join-Path $r.Backup 'appsettings.json'), is not there, so prod's appsettings.json was not brought back and may hold dev's settings"))
        $r.Thrown | Should -Not -Match 'was rolled back|were brought back from the backup too'
        $r.Thrown | Should -Match ([regex]::Escape("$(Join-Path $r.Backup 'appsettings.json') is not there now, so put it back from the latest known-good production file, then recycle app pool 'Prod'")) -Because 'no copy is named that is not there'
        $r = Invoke-TPromotion -CopyAppSettings $true -Step 'fails' -SettingsRestoreWrong $true
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -Match ([regex]::Escape("automatic rollback did not complete: prod's appsettings.json, $($r.ProdSettings), does not match the backup's copy, $(Join-Path $r.Backup 'appsettings.json'), after it was copied back, so it may hold dev's settings"))
        $r.Thrown | Should -Not -Match 'was rolled back'
    }

    It '-CopyAppSettings with no prod settings file before: the copy creates one, the step fails, and nothing is at that path afterwards' {
        $r = Invoke-TPromotion -NoProdSettings $true -CopyAppSettings $true -Step 'fails'
        $r.AtStep | Should -BeExactly (ConvertTo-TBase64 $script:TDevBytes) -Because 'the real Copy-FileChecked created the file'
        $r.SettingsPresent | Should -BeFalse -Because 'the backup has no settings file, so the mirror purges the one the copy created'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r -SettingsRestored)
    }

    It '-CopyAppSettings, the mirror fails before the step: the settings file is not touched' {
        $r = Invoke-TPromotion -CopyAppSettings $true -Mirror 'fails' -EditSettingsAfterBackup $script:TEditBytes
        $r.SettingsBytes | Should -BeExactly (ConvertTo-TBase64 $script:TEditBytes)
        $r.SettingsWrittenUtc | Should -Be $script:TEditTime
        $r.Binary | Should -BeExactly 'old build'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r) -Because 'the settings step never started, so the settings files were left as they are'
    }

    It 'a rollback robocopy that fails (exit 8, a crash''s negative code) starts the pool once and never says rolled back' {
        foreach ($exit in 8, -1073741819) {
            $r = Invoke-TPromotion -Mirror 'fails' -RollbackExit $exit
            $r.Prod | Should -BeLike "*$script:TOddName*"
            $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because "prod is always started, a rollback that exited $exit included"
            $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -Why "the rollback robocopy failed with exit code $exit, so prod's binaries may be part old, part new" -DbNote ", and the config database backup $($r.DbBackup), which is there")
            $r.Thrown | Should -Not -Match 'was rolled back|has been restored'
            $r.Output | Should -Not -Match 'Rolled back prod binaries'
        }
    }

    It 'a settings file that was there at the start (the script''s own preflight) and is gone after the rollback: not complete, prod started once, the verdict says it is missing' {
        $r = Invoke-TPromotion -Mirror 'fails' -SettingsVanish $true
        $r.SettingsPresent | Should -BeFalse
        $r.Binary | Should -BeExactly 'old build'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start' -Because 'prod is always started, and the verdict says its settings file is missing'
        $r.Thrown | Should -BeExactly (Get-TRestoredVerdict -Run $r -Why "prod's appsettings.json, $($r.ProdSettings), was a file when this promotion started and is not one now" -State 'missing' -SettingsSaid (Get-TSettingsSaid -Run $r))
        $r.Thrown | Should -Not -Match 'mixture|To put prod right by hand' -Because 'the rollback''s copy restored the old build'
        $r.Thrown | Should -Not -Match 'Leave out its appsettings\*\.json files too' -Because 'leaving the settings files out would leave the file the pool needs missing'
        $r.Output | Should -Not -Match 'Rolled back prod binaries'
    }

    It 'a check of the settings file that itself fails counts as not complete, and its error is in the verdict' {
        $r = Invoke-TPromotion -Mirror 'fails' -ProbeFails 'settings'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -BeExactly (Get-TRestoredVerdict -Run $r -Why "the check of $($r.ProdSettings) failed" -State 'unverified' -SettingsSaid (Get-TSettingsSaid -Run $r -CheckError "the check of $($r.ProdSettings) failed"))
    }

    It 'a missing settings file with a start that failed: the file''s recovery holds for every pool state, and the pool is said down' {
        foreach ($exit in 0, 8) {
            $r = Invoke-TPromotion -Mirror 'fails' -SettingsVanish $true -RollbackExit $exit -StartFails $true
            $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
            $r.Thrown | Should -Match ([regex]::Escape((Get-TSettingsSaid -Run $r))) -Because "rollback exit $exit"
            $r.Thrown | Should -Match ([regex]::Escape("The prod app pool is also NOT running (App pool 'Prod' is 'Stopped' after 0 seconds, not Started. The application is DOWN.) - prod is DOWN until it is started by hand."))
            $r.Thrown | Should -Not -Match 'started without it|then recycle the pool\.|IIS reports app pool'
        }
    }

    It 'prod''s settings file is checked whatever the rollback copy answered, and a missing one is never left out of the recovery' {
        $why = "the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new"
        $db = ', and the config database backup {0}, which is there'
        # The file goes after the backup; the real settings step then refuses it, and the rollback's copy answers 8.
        $r = Invoke-TPromotion -SettingsVanish $true -RollbackExit 8
        $r.Output | Should -Match ([regex]::Escape("appsettings.json was not found: $($r.ProdSettings)")) -Because 'the real settings step met the missing file'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -Why $why -DbNote ($db -f $r.DbBackup) -SettingsNote $script:TExceptMissing -SettingsSaid (Get-TSettingsSaid -Run $r))
        $r.Thrown | Should -Not -Match 'Leave out its appsettings\*\.json files too'
        # The mirror fails, the file is gone, and the rollback's copy answers 8 or a crash's negative code.
        foreach ($exit in 8, -1073741819) {
            $r = Invoke-TPromotion -Mirror 'fails' -SettingsVanish $true -RollbackExit $exit
            $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -Why "the rollback robocopy failed with exit code $exit, so prod's binaries may be part old, part new" -DbNote ($db -f $r.DbBackup) -SettingsNote $script:TExceptMissing -SettingsSaid (Get-TSettingsSaid -Run $r))
        }
        # The check itself fails after a copy that answered 8.
        $r = Invoke-TPromotion -Mirror 'fails' -RollbackExit 8 -ProbeFails 'settings'
        $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -Why $why -DbNote ($db -f $r.DbBackup) -SettingsSaid (Get-TSettingsSaid -Run $r -CheckError "the check of $($r.ProdSettings) failed"))
        # No backup folder: nothing to roll back from, and no copy of the file to name.
        $r = Invoke-TPromotion -Mirror 'fails' -SettingsVanish $true -NoBackupFolder $true
        $r.Events | Should -BeExactly 'stop,mirror,start'
        $r.Thrown | Should -BeExactly ("Promotion failed and automatic rollback did not complete. Prod's folder $($r.Prod) may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete. There is no backup folder at $($r.Backup) to restore prod's files from." + (Get-TSettingsSaid -Run $r -CopySaid "This script holds no copy of it: $($r.Backup)\appsettings.json is not there now.") + $script:TStartedAgain)
    }

    It 'after a rollback no database backup is under prod, the live database keeps what was written after the backup, and the backup is named where it is' {
        $r = Invoke-TPromotion -Mirror 'fails'
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r)
        @(Get-ChildItem -LiteralPath $r.Prod -Recurse -Force -Filter 'exchangeadmin.*.db').Count | Should -Be 0 -Because 'the rollback excludes the database backup by its full path'
        $r.RollbackArgs | Should -Contain $r.DbBackup
        $r.RollbackArgs | Should -Not -Contain $r.DbName -Because 'a bare file name would match a same-named file anywhere in the tree'
        $r.LiveDbChanged | Should -Not -BeNullOrEmpty
        $r.LiveDbBytes | Should -BeExactly $r.LiveDbChanged -Because 'nothing copies the backup over the live database'
        (Get-Content -LiteralPath $r.DbBackup -Raw).Trim() | Should -BeExactly 'live config database' -Because 'the backup is where the message says'
        $r.Output | Should -Match ([regex]::Escape("A verified pre-promotion backup is at $($r.DbBackup) should you decide to restore it by hand"))
    }

    It 'a file named as the database backup, nested in the new build, is mirrored forward and rolled back like any other file' {
        $r = Invoke-TPromotion -Mirror 'fails' -NestedSameName $true
        $r.AfterMirror["nested\$($r.DbName)"] | Should -BeExactly 'only in the new build'
        $r.AfterMirror["kept\$($r.DbName)"] | Should -BeExactly 'the new build, which is longer'
        Test-Path -LiteralPath (Join-Path $r.Prod "nested\$($r.DbName)") | Should -BeFalse -Because 'the rollback purges what only the new build has'
        (Get-Content -LiteralPath (Join-Path $r.Prod "kept\$($r.DbName)") -Raw).Trim() | Should -BeExactly 'old build' -Because 'the rollback restores what the new build replaced'
        Test-Path -LiteralPath (Join-Path $r.Prod $r.DbName) | Should -BeFalse
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
    }

    It 'a database backup that was taken and is gone is not named as there; with no database, none is named' {
        $r = Invoke-TPromotion -Mirror 'fails' -DbBackupVanish $true
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r)
        $r.Output | Should -Not -Match 'A verified pre-promotion backup is at'
        $r.Output | Should -Match ([regex]::Escape("Its verified pre-promotion backup was taken to $($r.DbBackup), which is not there now."))
        $r = Invoke-TPromotion -Mirror 'fails' -ProbeFails 'dbBackup'
        $r.Output | Should -Match ([regex]::Escape("Its verified pre-promotion backup was taken to $($r.DbBackup), which could not be checked."))
        $r = Invoke-TPromotion -Mirror 'fails' -ConfigDb $false
        $r.Output | Should -Not -Match 'pre-promotion backup'
        $r.Output | Should -Match ([regex]::Escape("There was no config database at $($r.LiveDb) when this promotion started, so none was backed up"))
        @(Get-ChildItem -LiteralPath $r.Root -Recurse -Force -Filter 'exchangeadmin.*.db').Count | Should -Be 0
    }

    It 'the verdict of an incomplete rollback says what to copy by hand, from what is there' {
        $r = Invoke-TPromotion -CopyAppSettings $true -Step 'fails' -RollbackExit 8
        $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -CopySettings -Why "the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new" -DbNote ", and the config database backup $($r.DbBackup), which is there")
        $r = Invoke-TPromotion -Mirror 'fails' -RollbackExit 8 -ConfigDb $false
        $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -Why "the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new" -DbNote ' (no config database backup was taken)')
        $r = Invoke-TPromotion -Mirror 'fails' -RollbackExit 8 -DbBackupVanish $true
        $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -Why "the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new" -DbNote ", and the config database backup $($r.DbBackup), which was taken and is not there now")
        $r = Invoke-TPromotion -Mirror 'fails' -RollbackExit 8 -ProbeFails 'dbBackup'
        $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -Why "the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new" -DbNote ", and the config database backup $($r.DbBackup), which was taken and could not be checked")
        $r = Invoke-TPromotion -NoProdSettings $true -CopyAppSettings $true -Step 'fails' -RollbackExit 8
        $r.Thrown | Should -BeExactly (Get-TIncompleteVerdict -Run $r -CopySettings -NoSettingsAtStart -Why "the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new" -DbNote ", and the config database backup $($r.DbBackup), which is there")
        $r.SettingsPresent | Should -BeTrue -Because 'the rollback did not run, so the file the copy created is still there for the administrator to remove'
        $r = Invoke-TPromotion -CopyAppSettings $true -Step 'fails' -RollbackExit 8 -BackupDuringRollback 'gone'
        $r.Thrown | Should -BeExactly "Promotion failed and automatic rollback did not complete: the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new. Prod's folder $($r.Prod) may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete. There is no backup folder at $($r.Backup) to restore prod's files from. Prod's appsettings.json may hold dev's settings: this run had begun to replace it with dev's.$script:TStartedAgain"
        $r = Invoke-TPromotion -Mirror 'fails' -NoBackupFolder $true
        $r.Events | Should -BeExactly 'stop,mirror,start' -Because 'nothing was restored, and prod is still started'
        $r.Output | Should -Match 'No backup available for automatic rollback'
        $r.Thrown | Should -BeExactly "Promotion failed and automatic rollback did not complete. Prod's folder $($r.Prod) may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete. There is no backup folder at $($r.Backup) to restore prod's files from.$script:TStartedAgain"
    }

    It 'the backup folder and the database backup are checked as the kind they must be, as the verdict is written' {
        $why = "the rollback robocopy failed with exit code 8, so prod's binaries may be part old, part new"
        foreach ($during in 'file', 'gone') {
            $r = Invoke-TPromotion -Mirror 'fails' -RollbackExit 8 -BackupDuringRollback $during
            $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
            $r.Thrown | Should -BeExactly "Promotion failed and automatic rollback did not complete: $why. Prod's folder $($r.Prod) may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete. There is no backup folder at $($r.Backup) to restore prod's files from.$script:TStartedAgain" -Because "the backup folder is checked as the verdict is written ($during)"
        }
        $r = Invoke-TPromotion -Mirror 'fails' -RollbackExit 8 -ProbeFails 'backup'
        $r.Thrown | Should -BeExactly "Promotion failed and automatic rollback did not complete: $why. Prod's folder $($r.Prod) may be a mixture of new and old files: a copy may have partly run, and the rollback did not complete. The backup folder $($r.Backup) could not be checked, so whether prod's files can be restored from it is not known.$script:TStartedAgain"
        $r = Invoke-TPromotion -Mirror 'fails' -DbBackupIsDir $true
        $r.Output | Should -Not -Match 'A verified pre-promotion backup is at' -Because 'a folder at that path is not the database backup'
        $r.Output | Should -Match ([regex]::Escape("Its verified pre-promotion backup was taken to $($r.DbBackup), which is not there now."))
    }

    It 'a folder standing where the database backup file was: the rollback copies nothing from that path into prod' {
        # robocopy's /XF matches files only, so a folder at the excluded path would be mirrored into
        # the site folder; the rollback names that path under /XD as well.
        $r = Invoke-TPromotion -Mirror 'fails' -DbBackupIsDir $true
        Test-Path -LiteralPath (Join-Path $r.Backup "$($r.DbName)\inside.txt") -PathType Leaf | Should -BeTrue -Because 'the folder is really there in the backup'
        Test-Path -LiteralPath (Join-Path $r.Prod $r.DbName) | Should -BeFalse -Because 'nothing at the database backup''s path reaches the site folder, file or folder'
        $xd = [array]::IndexOf($r.RollbackArgs, '/XD')
        $xd | Should -BeGreaterThan 0
        @($r.RollbackArgs[$xd..($r.RollbackArgs.Count - 1)]) | Should -Contain $r.DbBackup -Because 'the path is excluded as a folder'
        $xf = [array]::IndexOf($r.RollbackArgs, '/XF')
        $xf | Should -BeGreaterThan 0
        @($r.RollbackArgs[$xf..($xd - 1)]) | Should -Contain $r.DbBackup -Because 'and as a file'
        $r.Binary | Should -BeExactly 'old build'
        $r.Events | Should -BeExactly 'stop,mirror,rollback,start'
        $r.Thrown | Should -BeExactly (Get-TRolledBackVerdict -Run $r)
        $r.Output | Should -Match ([regex]::Escape("Its verified pre-promotion backup was taken to $($r.DbBackup), which is not there now.")) -Because 'a folder at that path is not the backup file'
    }

    It 'a dry run prints the recovery for this run''s switches' {
        $Apply = $false; $ProdAppPoolName = 'Prod'; $prodConfigDbPath = Join-Path $TestDrive 'shared\exchangeadmin.db'
        $backup = Join-Path $TestDrive "$script:TOddName\backups\ExchangeAdminWeb.backup.1"; $prod = Join-Path $TestDrive "$script:TOddName\Prod"
        $prodAppSettings = Join-Path $prod 'appsettings.json'
        $null = $Apply, $ProdAppPoolName, $prodConfigDbPath, $backup, $prod, $prodAppSettings
        $tail = ", plus /XF of the database backup's full path when a database backup is taken, /XD logs config and that same full path, so nothing at it is copied, file or folder. The rollback is complete only if (1) that robocopy runs and exits 0 to 7, (2) $prodAppSettings, if it was a file when the promotion started, is a file afterwards, and (3) that check itself succeeds; otherwise the verdict says what to copy by hand from $backup. Either way app pool Prod is started again"
        $CopyAppSettings = $false
        $printed = @(. $script:TPlan 6>&1 | ForEach-Object { "$_" } | Where-Object { $_ -like 'DRY  If the mirror*' })
        $printed.Count | Should -Be 1
        $printed[0] | Should -BeExactly "DRY  If the mirror or the settings step fails: robocopy $backup $prod /MIR /XF appsettings*.json (prod's settings files are left as they are)$tail"
        $CopyAppSettings = $true; $null = $CopyAppSettings
        $printed = @(. $script:TPlan 6>&1 | ForEach-Object { "$_" } | Where-Object { $_ -like 'DRY  If the mirror*' })
        $printed.Count | Should -Be 1
        $printed[0] | Should -BeExactly "DRY  If the mirror or the settings step fails: robocopy $backup $prod /MIR /XF appsettings*.json if the mirror fails (prod's settings files are left as they are), and no settings exclusion if the settings step fails (prod's settings files come back from the backup, and its appsettings.json is then copied back by name, undoing the copy of dev's)$tail"
    }
    It 'the settings writer with no prod file: only a dry run with -CopyAppSettings plans; a dry run without it and a real run refuse' {
        $ast = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path (Join-Path $PSScriptRoot '..\..\tools\promote-dev-to-prod.ps1')).Path, [ref]$null, [ref]$null)
        $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Set-AppsettingsPathBase' }, $true)
        . ([scriptblock]::Create($fn.Extent.Text))
        $missing = Join-Path $TestDrive ([guid]::NewGuid().ToString('N') + '\appsettings.json')
        $Apply = $false; $CopyAppSettings = $true
        $printed = @(Set-AppsettingsPathBase -AppSettingsPath $missing -PathBase '/Prod' 6>&1 | ForEach-Object { "$_" })
        ($printed -join "`n") | Should -Match ([regex]::Escape("Set Application:PathBase in $missing to /Prod")) -Because 'the planned copy would supply the file'
        $CopyAppSettings = $false
        { Set-AppsettingsPathBase -AppSettingsPath $missing -PathBase '/Prod' 6>$null } | Should -Throw -ExpectedMessage "appsettings.json was not found: $missing" -Because 'no copy would supply the file, so the dry run refuses as a real run does'
        foreach ($copy in $true, $false) {
            $Apply = $true; $CopyAppSettings = $copy; $null = $Apply, $CopyAppSettings
            { Set-AppsettingsPathBase -AppSettingsPath $missing -PathBase '/Prod' 6>$null } | Should -Throw -ExpectedMessage "appsettings.json was not found: $missing"
        }
    }

}

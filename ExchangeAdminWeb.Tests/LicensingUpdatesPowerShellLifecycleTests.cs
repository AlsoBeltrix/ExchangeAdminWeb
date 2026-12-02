using System.Management.Automation;
using System.Management.Automation.Runspaces;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// psl-2. Runs the service's actual resolve and apply sequences on an opened local runspace whose
/// functions stand in for Import-Module, Get-ADUser and Set-ADUser. No AD module, directory,
/// credential use or network connection is involved.
///
/// Two SDK facts make a retained error record harmful: <c>Commands.Clear()</c> and a new
/// <c>Invoke()</c> leave <c>Streams.Error</c> intact, and <c>HadErrors</c> after an invocation is
/// true while the stream holds any record, stale ones included. A record one row left behind
/// therefore became a later row's reported error, and made a later row's clean write report Error.
/// </summary>
public sealed class LicensingUpdatesPowerShellLifecycleTests
{
    private const string License = "E5";
    private static readonly (string username, string password, string domain) Creds =
        ("svc-licensing", "not-a-secret", "EXAMPLE");

    // Each account's objectGUID, by which its write and read-back are addressed.
    private static string GuidOf(string name) => name switch
    {
        "one" => "0a1b2c3d-0000-4000-8000-000000000001",
        "two" => "0a1b2c3d-0000-4000-8000-000000000002",
        _ => "0a1b2c3d-0000-4000-8000-0000000000ff",
    };

    private const string Controller = "dc1.example.test";

    // Row 'one' leaves a record on the stream and then fails, as a partial remote failure can.
    private static readonly string OneFailsAfterARecord =
        $"if ($Identity -eq '{GuidOf("one")}') {{ Write-Error 'row one context' -ErrorAction Continue; throw 'row one failed' }}";

    // Answers the resolve (-LDAPFilter), the apply re-read (-Identity by DN) and the read-back (-Identity by objectGUID)
    // shapes; an account shows the value last written to it.
    private const string FoundUser = """
        $name = if ($Identity -match '^CN=([^,]*)') { $Matches[1] } elseif ($Identity) { $global:names["$Identity"] } else { $LDAPFilter -replace '^\(\|\(userPrincipalName=([^)]*)\).*$', '$1' }
        $value = if ($global:written.ContainsKey($name)) { $global:written[$name] } else { 'E3' }
        [pscustomobject]@{ DisplayName = $name; UserPrincipalName = "$name@example.test"; SamAccountName = $name; mail = "$name@example.test"; DistinguishedName = "CN=$name,DC=example,DC=test"; ObjectGUID = $global:guids[$name]; extensionAttribute11 = $value }
        """;

    [Fact]
    public async Task ApplyChanges_LaterRowFailure_ReportsItsOwnErrorOnly()
    {
        using var session = new Session(setAdUser: OneFailsAfterARecord + "\n" +
            $"if ($Identity -eq '{GuidOf("two")}') {{ Write-Error 'row two failed' -ErrorAction Continue }}");

        var results = await session.Apply("one", "two");

        // Row one threw before its stand-in wrote: the read-back does not show the value, so it fails with its own error.
        // Row two reported an error and wrote: the read-back shows the value, so it is updated, its error kept.
        Assert.Collection(results,
            one => AssertRow(one, "one", "Error", "row one failed"),
            two =>
            {
                Assert.Equal("Success", two.Status);
                Assert.Contains("row two failed", two.Error, StringComparison.Ordinal);
                Assert.DoesNotContain("row one", two.Error, StringComparison.Ordinal);
            });
        Assert.Equal("E3", session.ValueOf("one"));
        Assert.Equal(License, session.ValueOf("two"));
        // Each row ran only its own commands: nothing replayed. Each is located, re-read, written and read back on one
        // controller, by its objectGUID - the read-back made after a write that ended in an error too.
        Assert.Equal([
            "Import-Module|ActiveDirectory",
            "Get-ADDomainController|example.test", $"Get-ADUser|{GuidOf("one")}|{Controller}", $"Set-ADUser|{GuidOf("one")}|E5|{Controller}",
            $"Get-ADUser|{GuidOf("one")}|{Controller}",
            "Get-ADDomainController|example.test", $"Get-ADUser|{GuidOf("two")}|{Controller}", $"Set-ADUser|{GuidOf("two")}|E5|{Controller}",
            $"Get-ADUser|{GuidOf("two")}|{Controller}"
        ], session.Calls);
        session.AssertClean();
    }

    [Fact]
    public async Task ApplyChanges_CleanWriteAfterAFailedRow_IsReportedSuccess()
    {
        using var session = new Session(setAdUser: OneFailsAfterARecord);

        var results = await session.Apply("one", "two");

        Assert.Collection(results,
            one => AssertRow(one, "one", "Error", "row one failed"),
            two =>
            {
                AssertRow(two, "two", "Success", null);
                Assert.Equal("E3", two.PreviousValue);
                Assert.Equal(License, two.NewValue);
            });
        session.AssertClean();
    }

    [Fact]
    public async Task ApplyChanges_ImportNoise_DoesNotFailTheFirstWrite()
    {
        using var session = new Session(importModule: "Write-Error 'import noise' -ErrorAction Continue");

        var results = await session.Apply("one");

        AssertRow(Assert.Single(results), "one", "Success", null);
        session.AssertClean();
    }

    // Control: the fix must not drop a row's OWN diagnostics before its consumer reads them. The stand-in writes the value
    // after its errors, as a controller that commits the attribute and loses the reply does: the read-back shows the
    // value, so the row is updated - its first error kept in its detail - and the next row is untouched by it.
    [Fact]
    public async Task ApplyChanges_ARowsOwnNonTerminatingErrors_AreKeptInItsDetail_AndTheReadBackDecides()
    {
        using var session = new Session(setAdUser:
            $"if ($Identity -eq '{GuidOf("one")}') {{ Write-Error 'row one first' -ErrorAction Continue; Write-Error 'row one second' -ErrorAction Continue }}");

        var results = await session.Apply("one", "two");

        Assert.Collection(results,
            one =>
            {
                Assert.Equal("Success", one.Status);
                Assert.Equal(License, one.NewValue);
                Assert.Contains("row one first", one.Error, StringComparison.Ordinal);
            },
            two => AssertRow(two, "two", "Success", null));
        Assert.Equal(License, session.ValueOf("one"));
        session.AssertClean();
    }

    // A write that ended in an error and an account that cannot be read back after it: the write may have landed, so the
    // row is not confirmed - never failed, never updated - and the write's error is kept.
    [Fact]
    public async Task ApplyChanges_AWriteErrorThenAnUnreadableReadBack_IsNotConfirmed()
    {
        using var session = new Session(
            getAdUser: $"if ($Identity -eq '{GuidOf("one")}' -and $Properties -notcontains 'DistinguishedName') {{ throw 'read-back failed' }}\n" + FoundUser,
            setAdUser: $"if ($Identity -eq '{GuidOf("one")}') {{ throw 'reply lost' }}");

        var results = await session.Apply("one");

        var row = Assert.Single(results);
        Assert.Equal(LicensingUpdatesService.NotConfirmedStatus, row.Status);
        Assert.Contains("reply lost", row.Error, StringComparison.Ordinal);
        Assert.Contains("could not be read back", row.Error, StringComparison.Ordinal);
        session.AssertClean();
    }

    [Fact]
    public void ResolveUsers_FailedLookupThenFoundUser_LeavesNoRecordsBehind()
    {
        using var session = new Session(getAdUser:
            "if ($LDAPFilter -like '*=one)*') { Write-Error 'lookup context' -ErrorAction Continue; throw 'lookup failed' }\n" + FoundUser);

        var rows = session.Resolve("one", "two");

        Assert.Collection(rows,
            one =>
            {
                Assert.Null(one.Principal);
                Assert.Equal("lookup failed", one.Error);
            },
            two =>
            {
                Assert.Equal("CN=two,DC=example,DC=test", two.Principal?.DistinguishedName);
                Assert.Equal("E3", two.CurrentValue);
                Assert.Null(two.Error);
            });
        session.AssertClean();
    }

    [Fact]
    public void ResolveUsers_ImportNoise_LeavesNoRecordsBehind()
    {
        using var session = new Session(importModule: "Write-Error 'import noise' -ErrorAction Continue");

        var row = Assert.Single(session.Resolve("two"));

        Assert.Equal("CN=two,DC=example,DC=test", row.Principal?.DistinguishedName);
        session.AssertClean();
    }

    [Fact]
    public void ResolveUsers_TheSnapshotCarriesTheUsersObjectSid_SoARenamedProtectedUserIsComparedByIt()
    {
        // rev-b2. The protection check compares a protected user row by SID alone; the preview's snapshot left the SID out,
        // so the check fell back to the row's stored label and a protected user whose UPN and mail had changed passed.
        const string sid = "S-1-5-21-111111111-222222222-333333333-4242";
        using var session = new Session(getAdUser: $$"""
            if ($Properties -notcontains 'objectSid') { throw 'objectSid was not asked for' }
            [pscustomobject]@{ DisplayName = 'Renamed'; UserPrincipalName = 'renamed@example.test'; SamAccountName = 'renamed'; mail = 'renamed@example.test'; DistinguishedName = 'CN=renamed'; ObjectGUID = 'guid-renamed'; objectSid = [System.Security.Principal.SecurityIdentifier]::new('{{sid}}'); extensionAttribute11 = 'E3' }
            """);

        var row = Assert.Single(session.Resolve("renamed@example.test"));

        Assert.Null(row.Error);
        Assert.Equal(sid, row.Principal?.ObjectSid);
        session.AssertClean();
    }

    private static LicensePreviewRow PreviewRow(string name) => new(name,
        new ResolvedDirectoryPrincipal("OnPremAD", name, $"{name}@example.test", name,
            $"{name}@example.test", $"CN={name},DC=example,DC=test", GuidOf(name), null),
        "E3", License, null);

    private static void AssertRow(LicenseApplyRow row, string name, string status, string? error)
    {
        Assert.Equal(name, row.InputIdentity);
        Assert.Equal(status, row.Status);
        Assert.Equal(error, row.Error);
    }

    private sealed class Session : IDisposable
    {
        private readonly Runspace _runspace = RunspaceFactory.CreateRunspace();
        private readonly LicensingUpdatesService _service =
            new(null!, null!, null!, null!, null!, null!, NullLogger<LicensingUpdatesService>.Instance);

        public PowerShell Ps { get; } = PowerShell.Create();
        public List<string> Calls { get; } = new();

        // Plain (non-advanced) functions: ErrorAction binds as an ordinary parameter, so an
        // injected throw stays terminating at the SDK boundary, as in the psl-1 stand-ins.
        public Session(string importModule = "", string getAdUser = FoundUser, string setAdUser = "")
        {
            _runspace.Open();
            _runspace.SessionStateProxy.SetVariable("calls", Calls);
            using (var init = PowerShell.Create())
            {
                init.Runspace = _runspace;
                init.AddScript($$"""
                    $global:guids = @{ one = '{{GuidOf("one")}}'; two = '{{GuidOf("two")}}'; renamed = '{{GuidOf("renamed")}}' }
                    $global:names = @{}
                    foreach ($n in $global:guids.Keys) { $global:names[$global:guids[$n]] = $n }
                    $global:written = @{}
                    function global:Import-Module {
                        param($Name, $ErrorAction)
                        $global:calls.Add("Import-Module|$Name")
                        {{importModule}}
                    }
                    function global:Get-ADDomainController {
                        param([switch]$Discover, $Service, [switch]$Writable, [switch]$ForceDiscover, $DomainName, $ErrorAction)
                        $global:calls.Add("Get-ADDomainController|$DomainName")
                        [pscustomobject]@{ HostName = '{{Controller}}'; Domain = $DomainName }
                    }
                    function global:Get-ADUser {
                        param($Identity, $LDAPFilter, $Properties, $Credential, $ErrorAction, $Server)
                        $global:calls.Add("Get-ADUser|$Identity$LDAPFilter$(if ($Server) { "|$Server" })")
                        {{getAdUser}}
                    }
                    function global:Set-ADUser {
                        param($Identity, $Replace, $Credential, $ErrorAction, $Server)
                        $global:calls.Add("Set-ADUser|$Identity|$($Replace['extensionAttribute11'])|$Server")
                        {{setAdUser}}
                        $global:written[$global:names["$Identity"]] = $Replace['extensionAttribute11']
                    }
                    """);
                init.Invoke();
                Assert.Empty(init.Streams.Error);
            }
            Ps.Runspace = _runspace;
        }

        public async Task<List<LicenseApplyRow>> Apply(params string[] names)
        {
            var rows = names.Select(PreviewRow).ToList();
            var protection = rows.ToDictionary(r => r.Principal!.ObjectGuid!,
                _ => ProtectedPrincipalResult.NotProtected(), StringComparer.OrdinalIgnoreCase);
            var run = await _service.ApplyChangesAsync(Ps, rows, License, Creds, protection, new Dictionary<string, string>(),
                new HashSet<string>(), LicensingUpdatesRecheckBeforeWriteTests.Granting());
            return run.Rows;
        }

        public List<LicensePreviewRow> Resolve(params string[] identities) =>
            _service.ResolveUsers(Ps, identities.ToList(), License, Creds);

        // The value the stand-in account holds now: the last one written to it, or its value before the run.
        public string? ValueOf(string name)
        {
            var written = (System.Collections.Hashtable)_runspace.SessionStateProxy.GetVariable("written");
            return written.ContainsKey(name) ? written[name]?.ToString() : "E3";
        }

        public void AssertClean()
        {
            Assert.Empty(Ps.Streams.Error);
            Assert.Empty(Ps.Commands.Commands);
        }

        public void Dispose()
        {
            Ps.Dispose();
            _runspace.Dispose();
        }
    }
}

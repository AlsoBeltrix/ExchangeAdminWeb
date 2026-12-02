using System.Collections;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.GroupManagement;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Each AD Group Management write - a member's add and removal, one at a time or in a batch - asks the operator's
/// permission again as the last thing the service awaits before the write is sent: after the member and the group have
/// been resolved and put through the protection checks, the session opened and the membership read. An operator whose
/// permission goes in that time writes nothing and is refused as an operator without it is; one whose permission cannot
/// be read is refused in the shared piece's words; a protected group's servicer grant is decided again there. A batch
/// asks before each member's write, and a refusal part-way stops the rest and says what was written. The write and its
/// read-back are bound to the group's objectGUID: a group renamed meanwhile is written, and a removal is believed only
/// from a group that was read.
/// </summary>
/// <remarks>
/// The compiled page's handlers, driven by reflection over the real <see cref="GroupManagementService"/> write paths, with
/// the member and the group resolved by stand-ins, a scripted protection check, the real servicer decisions over a
/// stand-in store and a local PowerShell session standing in for the directory. What the administrator is shown is read
/// from the page's rendered markup, and the renderer's own check of the tree is made.
/// </remarks>
public sealed class GroupManagementRecheckBeforeWriteTests : IDisposable
{
    // Each ask asks the module's permission, then the permission that writes to the directory.
    private const string Policy = "GroupManagement";
    private const string WritePolicy = "GroupManagementOnPrem";
    private const string GroupDn = "CN=Finance Team,OU=Groups,DC=contoso,DC=test";
    private const string RenamedGroupDn = "CN=Finance Team Renamed,OU=Groups,DC=contoso,DC=test";
    private const string ProtectedGroupRefusal = "This group is a protected principal and its membership cannot be changed. Operation not permitted.";

    private static readonly Guid GroupGuid = Guid.Parse("6c1f3e2a-4b5d-4e6f-8a9b-0c1d2e3f4a5b");

    private static readonly GroupInfo Finance = new()
    {
        Name = "Finance Team",
        Email = "finance@contoso.test",
        Identity = GroupDn,
        SamAccountName = "fin-team",
        ManagedBy = "",
    };

    private static readonly (string Mail, string Name, string Dn, string Guid)[] People =
    [
        ("jo.doe@contoso.test", "Jo Doe", "CN=Jo Doe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000001"),
        ("al.roe@contoso.test", "Al Roe", "CN=Al Roe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000002"),
        ("mo.poe@contoso.test", "Mo Poe", "CN=Mo Poe,OU=Users,DC=contoso,DC=test", "0a1b2c3d-0000-4000-8000-000000000003"),
    ];

    private readonly RecheckBeforeWriteHarness _h = new();
    private readonly GraphVaultHarness _vault = new();
    private readonly StandInDirectory _dir = new();
    private readonly StandInProtection _protection;
    private readonly StandInGroups _service;

    public GroupManagementRecheckBeforeWriteTests()
    {
        _protection = new StandInProtection(_vault);
        _service = new StandInGroups(_protection, _h.Servicers, _dir);
        _dir.Seen += _h.Sequence.Add;
    }

    public void Dispose()
    {
        _h.Dispose();
        _vault.Dispose();
    }

    public static TheoryData<string, bool> WritesAndWithdrawals() => new()
    {
        { "Add", false }, { "Add", true }, { "Remove", false }, { "Remove", true },
    };

    public static TheoryData<string> Writes() => new() { "Add", "Remove" };

    // ---- one member ------------------------------------------------------------------------------------------------

    // The permission goes once the member and the group have been checked and the membership read - the last thing
    // before the write - and nothing is written: the refusal an operator without the permission gets, marked as found
    // at the re-check, on the rendered page, with no mail.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task PermissionWithdrawnAfterTheEarlierChecks_WritesNothing_AndRecordsTheRefusal(string write, bool byRevokingTheCircuit)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.Withdraw(byRevokingTheCircuit));

        await Run(page, write);

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        Assert.Equal(2, _h.Asked.Count(asked => asked == Policy));
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(ActionOf(write), Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The circuit's own revocation mark is set before the write while the operator it holds still passes every policy:
    // only a page and a service that read the circuit's mark refuse.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task TheCircuitMarkedRevokedAfterTheEarlierChecks_WritesNothing_WhileTheOperatorStillPasses(string write)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, _h.MarkTheCircuitRevoked);

        await Run(page, write);

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        Assert.True(_h.Permitted);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // A permission that cannot be read is a refusal - nothing written - said as unreadable, never as a denial: at the
    // page's own ask, before anything is looked up, or at the service's, before the write.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task APermissionThatCannotBeRead_IsRefused_WritesNothing_AndSaysSo(string write, bool atTheServicesAsk)
    {
        var page = PageFor(write);
        if (atTheServicesAsk)
            AtTheMembershipRead(1, () => _h.PermissionStoreUnreadable = true);
        else
            _h.PermissionStoreUnreadable = true;

        await Run(page, write);

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        if (!atTheServicesAsk)
            Assert.Empty(_dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atTheServicesAsk);
        var shown = RenderedText(page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization denied", shown, StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The order is the rule: the service's ask comes after the membership read and everything before it, and only the
    // write follows it. The write goes, by the group's objectGUID, and is confirmed by the read-back.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task PermissionHeldThroughout_IsAskedLast_AndTheWriteIsSent(string write)
    {
        var page = PageFor(write);

        await Run(page, write);

        var lastAsk = _h.Sequence.FindLastIndex(step => step == $"ask {WritePolicy}");
        var firstRead = _h.Sequence.IndexOf(StandInDirectory.MembershipCall);
        var theWrite = _h.Sequence.IndexOf(StandInDirectory.WriteCall);
        Assert.True(firstRead >= 0 && lastAsk > firstRead && theWrite == lastAsk + 1,
            $"the ask is not the last step before the write: {string.Join(" | ", _h.Sequence)}");
        Assert.Equal(GroupGuid.ToString(), _dir.WrittenIdentities.Single());
        Assert.Equal(write == "Add", _dir.Members.Contains(People[0].Dn));

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Contains(write == "Add" ? "added to" : "removed from", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A protected group's servicer grant is decided again at the send, from the servicer entry as it stands then: a
    // grant withdrawn after the check writes nothing and is the protected group's refusal, announced as such.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AProtectedGroupsServicerGrantWithdrawnBeforeTheSend_WritesNothing_AndIsTheGroupsRefusal(string write)
    {
        _protection.GroupProtected = true;
        _h.SetServicers("GroupManagement", ServicerGroup);
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.SetServicers("GroupManagement"));

        await Run(page, write);

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(ProtectedGroupRefusal, Text(row, "error"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck: true);
        Assert.Contains(ProtectedGroupRefusal, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A servicer entry that cannot be read at the send says nothing of the operator's grant: a check that could not be
    // made, nothing written, and not the protected group's refusal.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AProtectedGroupsServicerEntryUnreadableAtTheSend_WritesNothing_AndSaysSo(string write)
    {
        _protection.GroupProtected = true;
        _h.SetServicers("GroupManagement", ServicerGroup);
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _h.SectionStore.ReadsFail = true);

        await Run(page, write);

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- a batch ---------------------------------------------------------------------------------------------------

    // The permission goes between two members' writes: the first stands and is reported, the second is refused at the
    // service's ask and not written, the third is not attempted, and the page and the batch's row and mail say what was
    // written and what was not - never that nothing was.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchWhosePermissionGoesBetweenTwoWrites_StopsThere_AndSaysWhatWasWritten(string write)
    {
        var page = BatchPageFor(write);
        // Each member's write reads the membership twice, before and after: the third read is the second member's.
        AtTheMembershipRead(3, () => _h.Permitted = false);

        await RunBatch(page, write);

        Assert.Equal(1, _dir.Calls.Count(call => call == StandInDirectory.WriteCall));
        Assert.Equal(write == "Add", _dir.Members.Contains(People[0].Dn));
        // The second member is as it was: not added, or still there.
        Assert.Equal(write == "Remove", _dir.Members.Contains(People[1].Dn));

        var rows = _h.AuditRows();
        var batch = rows.Single(r => Text(r, "action") == BatchActionOf(write));
        var detail = Text(batch, "error")!;
        Assert.StartsWith("Stopped part-way", detail, StringComparison.Ordinal);
        Assert.Contains($"1 of 3 member(s) {(write == "Add" ? "added" : "removed")}", detail, StringComparison.Ordinal);
        Assert.Contains("1 not attempted", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", detail, StringComparison.Ordinal);
        var refused = rows.Single(r => Text(r, "action") == ActionOf(write) && Text(r, "result") == "Failed");
        AssertRefusalRow(refused, "Authorization", foundAtRecheck: true);

        var shown = RenderedText(page);
        Assert.Contains("Stopped part-way", shown, StringComparison.Ordinal);
        Assert.Contains("Not attempted - the batch stopped", shown, StringComparison.Ordinal);
        var mail = Assert.Single(_h.AdminNotices());
        Assert.False(mail.Success);
        Assert.StartsWith("Stopped part-way", mail.Error, StringComparison.Ordinal);
    }

    // Refused at the first member's write: nothing was attempted, and the batch is recorded as the refusal it is.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ABatchWhosePermissionGoesBeforeTheFirstWrite_WritesNothing_AndIsRecordedAsTheRefusal(string write)
    {
        var page = BatchPageFor(write);
        AtTheMembershipRead(1, () => _h.PermissionStoreUnreadable = true);

        await RunBatch(page, write);

        Assert.DoesNotContain(StandInDirectory.WriteCall, _dir.Calls);
        var batch = _h.AuditRows().Single(r => Text(r, "action") == BatchActionOf(write));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(batch, "error"));
        AssertRefusalRow(batch, "Authorization", foundAtRecheck: true);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- bound to the group's objectGUID ---------------------------------------------------------------------------

    // The group is renamed between the membership read and the write: the write by its objectGUID still reaches it, and
    // a removal reported as done is one the directory shows done.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AGroupRenamedBeforeTheWrite_IsWrittenByItsObjectGuid_AndTheResultIsWhatTheDirectoryShows(string write)
    {
        var page = PageFor(write);
        AtTheMembershipRead(1, () => _dir.GroupDn = RenamedGroupDn);

        await Run(page, write);

        Assert.Equal(write == "Add", _dir.Members.Contains(People[0].Dn));
        Assert.Equal("Success", Text(Assert.Single(_h.AuditRows()), "result"));
        Assert.Contains(write == "Add" ? "added to" : "removed from", RenderedText(page), StringComparison.Ordinal);
    }

    // The group is renamed and the removal does not take: the read-back, by the group's objectGUID, finds the member
    // still there, and the removal is NOT reported as done.
    [Fact]
    public async Task AGroupRenamedBeforeARemovalThatDidNotTake_IsNotReportedRemoved()
    {
        var page = PageFor("Remove");
        AtTheMembershipRead(1, () =>
        {
            _dir.GroupDn = RenamedGroupDn;
            _dir.WritesFail = true;
        });

        await Run(page, "Remove");

        Assert.Contains(People[0].Dn, _dir.Members);
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        var shown = RenderedText(page);
        Assert.DoesNotContain("removed from", shown, StringComparison.Ordinal);
        Assert.Contains("Remove failed", shown, StringComparison.Ordinal);
    }

    // A group that cannot be read at the read-back says nothing of the member: the change is not confirmed, never done.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AGroupUnreadableAtTheReadBack_LeavesTheChangeNotConfirmed(string write)
    {
        var page = PageFor(write);
        _dir.Seen += call =>
        {
            if (call == StandInDirectory.WriteCall)
                _dir.GroupReadable = false;
        };

        await Run(page, write);

        Assert.Equal("Failed", Text(Assert.Single(_h.AuditRows()), "result"));
        var shown = RenderedText(page);
        Assert.Contains("could not be confirmed", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(write == "Add" ? "added to" : "removed from", shown, StringComparison.Ordinal);
    }

    // ---- the page --------------------------------------------------------------------------------------------------

    private static string ActionOf(string write) => write == "Add" ? "GroupManagement_AddMember" : "GroupManagement_RemoveMember";

    private static string BatchActionOf(string write) => write == "Add" ? "GroupManagement_BulkAddMembers" : "GroupManagement_BulkRemoveMembers";

    private static GroupMemberInfo Listed((string Mail, string Name, string Dn, string Guid) person) => new()
    {
        DisplayName = person.Name,
        Email = person.Mail,
        RecipientType = "User",
        MemberKind = "User",
        ObjectGuid = person.Guid,
        DistinguishedName = person.Dn,
    };

    // Runs once, at the n-th read of the membership.
    private void AtTheMembershipRead(int n, Action action)
    {
        var reads = 0;
        _dir.Seen += call =>
        {
            if (call == StandInDirectory.MembershipCall && ++reads == n)
                action();
        };
    }

    private Page PageFor(string write)
    {
        if (write == "Remove")
            _dir.Members.Add(People[0].Dn);
        return NewPage(write == "Remove" ? [Listed(People[0])] : []);
    }

    private Page BatchPageFor(string write)
    {
        if (write == "Remove")
        {
            foreach (var person in People)
                _dir.Members.Add(person.Dn);
        }

        var page = NewPage(write == "Remove" ? People.Select(Listed).ToList() : []);
        if (write == "Remove")
        {
            var selected = (HashSet<string>)typeof(Page).GetField("selectedGuids", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            foreach (var person in People)
                selected.Add(person.Guid);
        }
        else
        {
            SetField(page, "resolution", People.Select((person, i) => new BulkIdentityList.Resolution(
                new BulkIdentityList.Line(i + 1, person.Mail), BulkIdentityList.Status.Resolved,
                new BulkIdentityList.Candidate(person.Dn, "user", person.Name, person.Name, person.Mail, null, person.Mail, person.Guid), ""))
                .ToList());
        }

        return page;
    }

    private Page NewPage(List<GroupMemberInfo> members)
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        SetProperty(page, "GroupService", _service);
        SetField(page, "authChecked", true);
        SetField(page, "canManageOnPrem", true);
        SetField(page, "selectedGroup", Finance);
        SetField(page, "targetProtection", new TargetProtectionCheck(false, null, null));
        SetField(page, "memberList", new GroupMemberList { GroupName = Finance.Name, Members = members });
        SetField(page, "ticketNumber", Ticket);
        return page;
    }

    private static Task Run(Page page, string write)
    {
        if (write == "Add")
        {
            SetField(page, "newMember", People[0].Mail);
            return Call(page, "AddMember");
        }

        return Call(page, "RemoveMember", Listed(People[0]));
    }

    private static Task RunBatch(Page page, string write) =>
        Call(page, write == "Add" ? "AddResolvedAsync" : "RemoveSelectedAsync");

#pragma warning disable BL0006 // the page's render tree read back as text, the Comms10kOwnedJobsPageTests pattern
    private static string RenderedText(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        // The check the renderer itself makes of a component's output: a tree left with an element open is refused.
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [page]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006

    // ---- the stand-ins ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The directory a local session reads and writes: one group, known by its objectGUID and its current distinguished
    /// name, and its members by distinguished name. Each call is announced as it is taken.
    /// </summary>
    public sealed class StandInDirectory
    {
        public const string GroupReadCall = "directory: read the group";
        public const string MembershipCall = "directory: read the membership";
        public const string WriteCall = "directory: write the membership";

        private readonly object _lock = new();

        public string GroupDn { get; set; } = GroupManagementRecheckBeforeWriteTests.GroupDn;

        public bool GroupReadable { get; set; } = true;

        public bool WritesFail { get; set; }

        public HashSet<string> Members { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Calls { get; } = [];

        public List<string> WrittenIdentities { get; } = [];

        public event Action<string>? Seen;

        public void Record(string call)
        {
            lock (_lock)
                Calls.Add(call);
            Seen?.Invoke(call);
        }

        // The group answers to its objectGUID, and to the name it has now - never to a name it no longer has.
        public bool ReadsGroup(string identity) =>
            GroupReadable && (identity == GroupGuid.ToString() || string.Equals(identity, GroupDn, StringComparison.OrdinalIgnoreCase));

        // A membership filter matches only a group that can be read, named by its objectGUID or its current name.
        public bool MatchesMembership(string filter) =>
            GroupReadable && Members.Any(member =>
                filter == GroupManagementService.BuildDirectMembershipFilter(GroupGuid, member)
                || filter == GroupManagementService.BuildDirectMembershipFilter(GroupDn, member));

        public string? Write(string identity, Hashtable? add, Hashtable? remove)
        {
            lock (_lock)
                WrittenIdentities.Add(identity);
            if (WritesFail)
                return "The server is unwilling to process the request (stand-in).";
            if (!ReadsGroup(identity))
                return $"Directory object not found: '{identity}' (stand-in).";
            if (add?["member"] is string added)
                Members.Add(added);
            if (remove?["member"] is string removed)
                Members.Remove(removed);
            return null;
        }

        public Runspace Session()
        {
            var state = InitialSessionState.CreateDefault();
            state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoloadingPreference", "None", "no autoloading"));
            state.Variables.Add(new SessionStateVariableEntry("Dir", this, "the stand-in directory"));
            state.Commands.Add(new SessionStateFunctionEntry("Import-Module", "[CmdletBinding()] param($Name)"));
            state.Commands.Add(new SessionStateFunctionEntry("Get-ADObject", $$"""
                [CmdletBinding()] param($Identity, $LDAPFilter, $Credential, $Server, $Properties)
                if ($PSBoundParameters.ContainsKey('Identity')) {
                    $global:Dir.Record('{{GroupReadCall}}')
                    if ($global:Dir.ReadsGroup("$Identity")) { [pscustomobject]@{ DistinguishedName = $global:Dir.GroupDn } }
                    else { Write-Error "Cannot find an object with identity: '$Identity' (stand-in)." }
                    return
                }
                $global:Dir.Record('{{MembershipCall}}')
                if ($global:Dir.MatchesMembership("$LDAPFilter")) { [pscustomobject]@{ DistinguishedName = $global:Dir.GroupDn } }
                """));
            state.Commands.Add(new SessionStateFunctionEntry("Set-ADGroup", $$"""
                [CmdletBinding()] param($Identity, $Add, $Remove, $Credential, $Server, $Confirm)
                $global:Dir.Record('{{WriteCall}}')
                $failure = $global:Dir.Write("$Identity", $Add, $Remove)
                if ($failure) { Write-Error $failure }
                """));
            return RunspaceFactory.CreateRunspace(state);
        }
    }

    /// <summary>Protects the member or the group when told to; resolves nothing by the typed identity.</summary>
    private sealed class StandInProtection(GraphVaultHarness vault)
        : ProtectedPrincipalService(vault.Environment, vault.Config, vault.ModuleConfig, TestConfigStore.CreateProtectedPrincipal(vault.Root),
            vault.Delinea, NullLogger<ProtectedPrincipalService>.Instance)
    {
        public bool GroupProtected { get; set; }

        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> ResolveWithExchangeFallbackAsync(string identity) =>
            Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus)>((null, ResolutionStatus.NotFound));

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(ProtectedPrincipalResult.NotProtected());

        public override Task<ProtectedPrincipalResult> CheckWriteTargetAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(GroupProtected
                ? ProtectedPrincipalResult.Protected("protected for the test", "Target: protected group")
                : ProtectedPrincipalResult.NotProtected());
    }

    /// <summary>
    /// The real write paths, with the member and the group resolved as the stand-in directory holds them and the session
    /// opened on it. The member list reload answers from the directory.
    /// </summary>
    private sealed class StandInGroups(ProtectedPrincipalService protection, ProtectedPrincipalServicerService servicers, StandInDirectory dir)
        : GroupManagementService(null!, protection, servicers, NullLogger<GroupManagementService>.Instance)
    {
        internal override Runspace CreateDirectoryRunspace() => dir.Session();

        internal override Task<(string username, string password, string domain)?> GetCredentialsAsync(string purpose) =>
            Task.FromResult<(string username, string password, string domain)?>(("svc-groups", "not-a-secret", "CONTOSO"));

        internal override ResolvedMember ResolveMemberForWrite(
            (string username, string password, string domain) creds, string memberIdentity, string? memberDn, string? memberObjectGuid)
        {
            var person = People.Single(p => p.Dn == memberDn || p.Guid == memberObjectGuid || p.Mail == memberIdentity);
            return new(new ResolvedDirectoryPrincipal("Test-AD", person.Name, person.Mail, null, person.Mail, person.Dn, person.Guid, null),
                IsGroup: false, Error: null);
        }

        // The group as resolved before the write: by the name it had then.
        internal override ResolvedMember ResolveGroupForWrite((string username, string password, string domain) creds, string? samAccountName, string groupIdentity) =>
            new(new ResolvedDirectoryPrincipal("Test-AD", Finance.Name, string.Empty, Finance.SamAccountName, Finance.Email, GroupDn, GroupGuid.ToString(), null),
                IsGroup: true, Error: null);

        public override Task<GroupMemberList> GetMembersAsync(string groupIdentity, ClaimsPrincipal? actingUser, string? samAccountName = null) =>
            Task.FromResult(new GroupMemberList
            {
                GroupName = Finance.Name,
                Members = People.Where(p => dir.Members.Contains(p.Dn)).Select(Listed).ToList(),
            });
    }
}

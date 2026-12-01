using System.Management.Automation;
using System.Management.Automation.Runspaces;
using ExchangeAdminWeb.Services;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// How Mailbox Permissions' Send As read-back reads the rows a side answers with. The grantee's entries are weighed in
/// the order Windows weighs an object's - a Deny written on it, an allow written on it, an inherited Deny, an inherited
/// allow - by where each row says it is written; and each value is read as it arrives: by its own text when it crossed
/// a remoting boundary, by its number when only the number arrives.
/// </summary>
/// <remarks>
/// Rows built here; for the Exchange Online read-back, a local session whose Get-RecipientPermission answers them. No
/// Exchange.
/// </remarks>
public sealed class MailboxPermissionSendAsReadingTests
{
    private const string Grantee = "CONTOSO\\frank";

    // The two doubts a read-back says, in its own words.
    private const string InheritedDenyMayOverride = "an inherited Deny may override it";
    private const string DenyOfUnreportedInheritance = "a Deny whose inheritance was not reported may override it";

    // One on-premises Send As entry of the grantee: an allow or a Deny, written on the account (inherited false),
    // inherited (true), or on a row that carries no IsInherited at all (null).
    private static PSObject OnPremEntry(bool? inherited, bool deny = false) => inherited is { } reported
        ? Row(("User", Grantee), ("ExtendedRights", new[] { "Send-As" }), ("IsInherited", reported), ("Deny", deny), ("InheritanceType", "All"))
        : Row(("User", Grantee), ("ExtendedRights", new[] { "Send-As" }), ("Deny", deny), ("InheritanceType", "All"));

    // The grantee's allow and Deny, each written on the account, inherited, or of unreported inheritance. The read-back
    // says the grant is in effect, is not, or is in doubt by where each is written: a Deny written on the account beats
    // every allow; an allow written on it beats an inherited Deny; every allow inherited, or not known to be written on
    // the account, beside an inherited Deny is a doubt; and a Deny whose row does not say where it is written may be on
    // the account, which nothing is known to beat.
    [Theory]
    [InlineData(false, "none", true, null)]
    [InlineData(true, "none", true, null)]
    [InlineData(null, "none", true, null)]
    [InlineData(false, "written on the account", false, null)]
    [InlineData(true, "written on the account", false, null)]
    [InlineData(null, "written on the account", false, null)]
    [InlineData(false, "inherited", true, null)]
    [InlineData(true, "inherited", false, InheritedDenyMayOverride)]
    [InlineData(null, "inherited", false, InheritedDenyMayOverride)]
    [InlineData(false, "not reported", false, DenyOfUnreportedInheritance)]
    [InlineData(true, "not reported", false, DenyOfUnreportedInheritance)]
    [InlineData(null, "not reported", false, DenyOfUnreportedInheritance)]
    public void TheReadBackOfAGrant_WeighsTheGranteesAllowAndDeny_ByWhereEachIsWritten(bool? allowInherited, string deny, bool grants, string? doubt)
    {
        // The Deny by each way it carries Send As: naming it, denying full control of the account, denying every extended
        // right on it. Each is weighed alike; only the named allow is the grant's own entry.
        var denyInherited = deny switch { "written on the account" => (bool?)false, "inherited" => true, _ => null };
        PSObject[] denies = deny == "none"
            ? []
            : [OnPremEntry(denyInherited, deny: true), DenyBy("GenericAll", denyInherited), DenyBy("ExtendedRight", denyInherited)];

        foreach (var denying in denies.Length == 0 ? [null] : denies.Cast<PSObject?>())
        {
            var rows = new List<PSObject> { OnPremEntry(allowInherited) };
            if (denying is not null)
                rows.Add(denying);

            var reading = MailboxPermissionService.OnPremReading(rows);

            Assert.Equal(grants, reading.Grants);
            Assert.Equal(doubt, reading.Doubt);
            // A Deny that waiting cannot get past is one written on the account, or one that may be: never an inherited one.
            Assert.Equal(deny is "written on the account" or "not reported", reading.Denies);
            // The grantee's own entry is one written on the account, or one whose row does not say it is inherited.
            Assert.Equal(allowInherited != true, reading.Allows);
            Assert.Equal(allowInherited == true, reading.InheritedAllows);
        }
    }

    // A Deny of the grantee that carries Send As without naming it: of the access right given, with no extended right named.
    private static PSObject DenyBy(string accessRight, bool? inherited) => inherited is { } reported
        ? Row(("User", Grantee), ("AccessRights", new[] { accessRight }), ("ExtendedRights", null), ("IsInherited", reported), ("Deny", true), ("InheritanceType", "All"))
        : Row(("User", Grantee), ("AccessRights", new[] { accessRight }), ("ExtendedRights", null), ("Deny", true), ("InheritanceType", "All"));

    // ---- rows as remoting delivers them -----------------------------------------------------------

    // What a remoted row's values are made from: an object with a text of its own, and the two enums by their numbers.
    public sealed class RemotePrincipal(string name)
    {
        public override string ToString() => name;
    }

    public sealed class RemoteRight(string name)
    {
        public override string ToString() => name;
    }

    public enum RemoteInheritance { None, All, Descendents, SelfAndChildren, Children }

    public enum RemoteAccess { Allow, Deny }

    // A row serialized and deserialized, as a remoting boundary does to it: an object arrives as a property bag whose
    // own text is the original's, and an enum as its number whose own text is its name.
    private static PSObject Remoted(PSObject row) => (PSObject)PSSerializer.Deserialize(PSSerializer.Serialize(row, 3));

    private static PSObject RemotedOnPremEntry(string user, RemoteInheritance applies = RemoteInheritance.All) =>
        Remoted(Row(("User", new RemotePrincipal(user)), ("ExtendedRights", new[] { new RemoteRight("Send-As") }),
            ("IsInherited", false), ("Deny", false), ("InheritanceType", applies)));

    [Fact]
    public void ARemotedOnPremisesRow_IsReadByItsValuesOwnText_NotByTheirBaseObjects()
    {
        var onTheAccount = RemotedOnPremEntry("CONTOSO\\carol");
        var childOnly = RemotedOnPremEntry("CONTOSO\\henry", RemoteInheritance.Descendents);
        var childrenOnly = RemotedOnPremEntry("CONTOSO\\ivy", RemoteInheritance.Children);

        // The shapes are remoting's: the right is no longer its type - its name is its own text, not its base object's -
        // and the enum is a number.
        var rights = LanguagePrimitives.GetEnumerable(onTheAccount.Properties["ExtendedRights"].Value);
        Assert.NotNull(rights);
        var right = Assert.IsType<PSObject>(Assert.Single(rights.Cast<object>()));
        Assert.IsNotType<RemoteRight>(right.BaseObject);
        Assert.Equal("Send-As", right.ToString());
        Assert.NotEqual("Send-As", right.BaseObject.ToString());
        Assert.IsType<int>(Assert.IsType<PSObject>(childOnly.Properties["InheritanceType"].Value).BaseObject);

        // The right is read by its own text, and an entry for the objects below the account grants nothing on it.
        Assert.True(MailboxPermissionService.OnPremReading([onTheAccount]).Allows);
        Assert.False(MailboxPermissionService.OnPremReading([childOnly]).Allows);
        Assert.False(MailboxPermissionService.OnPremReading([childrenOnly]).Allows);
    }

    // Where only the number of an enum arrives, the number is read: 2 and 4 are the two child-only inheritance values.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void AnInheritanceTypeThatArrivesAsItsNumber_IsReadByItsNumber(int inheritance, bool appliesToTheAccount)
    {
        var row = Row(("User", "CONTOSO\\carol"), ("ExtendedRights", new[] { "Send-As" }), ("IsInherited", false), ("Deny", false), ("InheritanceType", inheritance));

        Assert.Equal(appliesToTheAccount, MailboxPermissionService.OnPremReading([row]).Allows);
    }

    // ---- Exchange Online: the read-back's own read ------------------------------------------------

    // A local session whose Get-RecipientPermission answers the rows it is handed, whatever is asked: the one read the
    // Exchange Online read-back makes.
    private static PowerShell SessionAnswering(PSObject[] rows)
    {
        var state = InitialSessionState.CreateDefault2();
        state.Variables.Add(new SessionStateVariableEntry("Rows", rows, null));
        state.Commands.Add(new SessionStateFunctionEntry("Get-RecipientPermission",
            "[CmdletBinding()] param($Identity, $Trustee, $AccessRights) foreach ($row in $Rows) { $row }"));
        var runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
        var powershell = PowerShell.Create();
        powershell.Runspace = runspace;
        return powershell;
    }

    // The read-back of a grant Exchange Online accepted, over the rows its read answers with; pauses counted.
    private static (RightOutcome Outcome, int Pauses) ReadBackOfAnAcceptedGrant(params PSObject[] rows)
    {
        using var powershell = SessionAnswering(rows);
        try
        {
            var pauses = 0;
            var outcome = MailboxPermissionService.ConfirmSendAsInExchangeOnline(powershell, new ExchangeServiceBase.ConnectionErrorTracker(),
                "shared.box@contoso.test", "frank@contoso.test", _ => pauses++, [], "", granted: true, RightOutcome.Ok("SendAs"));
            return (outcome, pauses);
        }
        finally
        {
            powershell.Runspace.Dispose();
        }
    }

    // An Exchange Online entry of the grantee, its AccessControlType arriving as its name, as its number, or as a
    // remoted enum - a number whose own text is the name.
    private static PSObject CloudEntry(RemoteAccess access, string arrivesAs)
    {
        object type = arrivesAs switch { "its name" => access.ToString(), "its number" => (int)access, _ => access };
        var row = Row(("Trustee", "frank@contoso.test"), ("AccessControlType", type), ("AccessRights", new[] { "SendAs" }), ("IsInherited", false));
        return arrivesAs == "a remoted value" ? Remoted(row) : row;
    }

    // A Deny is a Deny however its AccessControlType arrives - and an allow that arrives the same way is not one. The
    // grant's own entry alone is the grant confirmed; beside a Deny written on the mailbox it is not, the Deny is
    // named, and it is not read again: a Deny does not go away by waiting.
    [Theory]
    [InlineData("its name")]
    [InlineData("its number")]
    [InlineData("a remoted value")]
    public void AnExchangeOnlineDeny_IsReadWhetherItArrivesAsItsNameOrItsNumber(string arrivesAs)
    {
        var allow = CloudEntry(RemoteAccess.Allow, arrivesAs);
        var deny = CloudEntry(RemoteAccess.Deny, arrivesAs);

        var alone = ReadBackOfAnAcceptedGrant(allow);
        Assert.True(alone.Outcome.Succeeded, alone.Outcome.Error);

        var denied = ReadBackOfAnAcceptedGrant(allow, deny);
        Assert.Equal("Exchange Online accepted the grant, but a Deny entry for the grantee is on the mailbox and overrides it, so Send As is NOT confirmed in Exchange Online. "
            + "The command was accepted and the read-back shows the Deny: Send As is in effect only once that Deny entry is removed.",
            denied.Outcome.Error);
        Assert.True(denied.Outcome.AcceptedNotConfirmed); // written, not refused
        Assert.Equal(0, denied.Pauses);
    }
}

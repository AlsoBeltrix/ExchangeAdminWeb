using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a2d's harness: the Exchange writes of the four Exchange-written modules, driven for real
/// against stand-in cmdlets that record exactly what they were bound with.
/// </summary>
/// <remarks>
/// A real <see cref="ExoConnectionPool"/> over a temp SQLite config store; only
/// Connect-ExchangeOnline is replaced, through the internal connect seam, by an opened local
/// runspace whose functions stand in for the Exchange cmdlets (the psl-1 shape, as in
/// <see cref="ExchangeServiceBasePooledQueryTests"/>). <c>Get-Mailbox</c> and the other reads answer
/// from <see cref="Mailboxes"/>; every cmdlet records its bound parameters in <see cref="Calls"/>.
/// The on-prem and Active Directory paths get the same stand-ins through their own test seams
/// (<see cref="DefineOnPremSession"/>, <see cref="OpenDirectoryRunspace"/>). No Exchange module,
/// credential, directory or network connection is used.
/// </remarks>
internal sealed class ExchangeWriteHarness : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "eaw-a2d-" + Guid.NewGuid().ToString("N"));
    public IConfiguration Config { get; }
    public ModuleConfigService ModuleConfig { get; }
    public ModuleEnablementService Enablement { get; }
    public OperationTraceService Trace { get; }
    public JsonlLogService Jsonl { get; }
    public AuditService Audit { get; }
    public ExoConnectionPool Pool { get; }

    /// <summary>Every stand-in call in order: a Hashtable of its bound parameters plus <c>__Command</c>.</summary>
    public IList Calls { get; }

    /// <summary>
    /// Sweep item 28. Run as a <c>Set-Place</c> call is recorded - after the row's last look at its cancel and before any AD
    /// write: where a test cancels after Set-Place, or closes the directory runspaces (<see cref="CloseDirectoryRunspaces"/>)
    /// so a row's one directory session finds its runspace no longer open and opens another, which is how a test reaches the
    /// runspace and import steps of the City/State/Country write and the on-prem room-list add.
    /// </summary>
    public Action? AtSetPlace { get; set; }

    /// <summary>Sweep item 28. Closes every directory runspace this harness has opened.</summary>
    public void CloseDirectoryRunspaces()
    {
        lock (_directoryRunspaces)
        {
            foreach (var runspace in _directoryRunspaces)
                runspace.Close();
        }
    }

    /// <summary>Sweep item 28. How many directory runspaces this harness has opened.</summary>
    public int DirectoryRunspacesOpened => Volatile.Read(ref _directoryRunspacesOpened);

    private int _directoryRunspacesOpened;
    private readonly List<Runspace> _directoryRunspaces = [];

    /// <summary>
    /// Run as any call is recorded, with the command's name: where a test acts at a point inside a change - cancels as a
    /// read is made, say.
    /// </summary>
    public Action<string>? AtCall { get; set; }

    /// <summary>The call list: every call recorded, running <see cref="AtCall"/>, and a Set-Place call running <see cref="AtSetPlace"/>.</summary>
    private sealed class CallList(ExchangeWriteHarness harness) : ArrayList
    {
        public override int Add(object? value)
        {
            var index = base.Add(value);
            if (value is Hashtable { } call && call["__Command"] is string command)
            {
                harness.AtCall?.Invoke(command);
                if (command == "Set-Place")
                    harness.AtSetPlace?.Invoke();
            }
            return index;
        }
    }

    /// <summary>
    /// What the stand-in reads answer, keyed by any identity that resolves to the entry - the GUID,
    /// the primary address and any alias registered. Case-insensitive, as Exchange is.
    /// </summary>
    public Hashtable Mailboxes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// What the stand-in <c>Get-ADUser -Identity</c> answers, keyed by objectGUID - and, since aud-a2p, what the
    /// stand-in <c>Set-ADUser</c>'s <c>-Replace</c> changes, so a read-back sees what a write did.
    /// </summary>
    public Hashtable DirectoryObjects { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Command name to error message: that stand-in records its call, then throws the message - or, given an
    /// exception, throws it as it is, so it becomes the <c>InnerException</c> of what PowerShell throws; or,
    /// given an error record (<see cref="Refused"/>, <see cref="ServiceError"/>), throws that record, as the Exchange
    /// Online module's proxy rethrows the one it wrote. A message alone is a failure that shows neither a refusal nor a
    /// lost answer: its outcome reads unknown.
    /// </summary>
    /// <remarks>
    /// Only for a command the code calls with <c>-ErrorAction Stop</c> (or none). Called with
    /// <c>SilentlyContinue</c>, PowerShell suppresses the throw and the stand-in carries on and answers.
    /// </remarks>
    public Hashtable Failures { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Exchange command name to error message: that stand-in records its call, then refuses it as a real cmdlet refuses a
    /// change - a non-terminating error, and nothing changed. What becomes of it is the caller's <c>-ErrorAction</c>, as in
    /// PowerShell: <c>Stop</c> throws it, none leaves a record in the error stream, and <c>SilentlyContinue</c> leaves
    /// neither a throw nor a record - and here not the call's had-errors flag either (measured on this SDK; see
    /// <see cref="Flagged"/>), so nothing at all tells the caller.
    /// </summary>
    public Hashtable Refusals { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The error id of an error Exchange answered with, as the Exchange Online module builds it from an error response:
    /// the server, request id and time stamp of that response (the form on record from production). It says where
    /// the error came from - not that it is a refusal: an error at the service's edge carries the same. A refusal also
    /// names what the cmdlet refused, in its category (<see cref="Refused"/>).
    /// </summary>
    public const string AnsweredErrorId = "[Server=STANDIN,RequestId=00000000-0000-0000-0000-000000000001,TimeStamp=stand-in]";

    /// <summary>
    /// A failure for <see cref="Failures"/> that is a refusal by the cmdlet itself, <paramref name="message"/> its words:
    /// the error record the Exchange Online module builds from an error response - a plain exception under
    /// <see cref="AnsweredErrorId"/> - carrying the category the cmdlet refused under, and thrown as the module's proxy
    /// rethrows it. The category is the evidence: the same record with no category that names a refusal (use
    /// <see cref="ErrorCategory.NotSpecified"/>) is an error of the service that does not say what became of the command,
    /// as a bare string in <see cref="Failures"/> is.
    /// </summary>
    /// <param name="category">
    /// What the cmdlet refused under: an argument that is not valid by default; <see cref="ErrorCategory.PermissionDenied"/>,
    /// <see cref="ErrorCategory.ObjectNotFound"/> and <see cref="ErrorCategory.ResourceExists"/> are refusals too.
    /// </param>
    public static ErrorRecord Refused(string message, ErrorCategory category = ErrorCategory.InvalidArgument) =>
        new(new Exception(message), AnsweredErrorId, category, null);

    /// <summary>
    /// <see cref="Refused"/>, named for a command run in the on-premises session. The same refusal: the stand-in remote
    /// session hands an error Exchange answered the remote command with back as remoting does - a
    /// <see cref="RemotingErrorRecord"/> over a <see cref="RemoteException"/>, with the remote record's id and category, on
    /// the error stream of the stand-in <c>Invoke-Command</c>. Non-terminating, as in production, where a write's
    /// <c>Invoke-Command</c> sets no <c>-ErrorAction</c>; a read's sets Stop, and throws it.
    /// </summary>
    public static ErrorRecord RefusedOnPrem(string message, ErrorCategory category = ErrorCategory.InvalidArgument) => Refused(message, category);

    /// <summary>
    /// A failure for <see cref="Failures"/> that the far end answered with and that names no refusal by the cmdlet: the
    /// same record under <see cref="AnsweredErrorId"/>, in a category that is no refusal's - none by default, as a failure
    /// at the service's edge or a throttling answer carries; <see cref="ErrorCategory.ResourceUnavailable"/> or
    /// <see cref="ErrorCategory.OperationTimeout"/> for a transient failure of the cmdlet's own, such as an unavailable
    /// directory. It does not say what became of the command. On-premises it comes back as <see cref="RefusedOnPrem"/>'s
    /// does.
    /// </summary>
    public static ErrorRecord ServiceError(string message, ErrorCategory category = ErrorCategory.NotSpecified) =>
        new(new Exception(message), AnsweredErrorId, category, null);

    /// <summary>
    /// A failure for <see cref="Failures"/> in the one shape a refusal by Exchange Online has been RECORDED in from
    /// production: what the module's proxy builds from an error response and rethrows - a plain exception whose text is
    /// "id|type|message" with the id and the type empty, the server's exception as the module files it (no class name),
    /// under <see cref="AnsweredErrorId"/>, with no category and the reason "Exception". Nothing in it but its words says
    /// what Exchange refused: the rule reads it as an error that names no refusal. A flow that Exchange refuses in
    /// ordinary use - a Set with no entry to set, an entry that is already there - must come out right with THIS shape:
    /// no normal path may depend on a refusal being recognised. On-premises it comes back as a remote record that names
    /// nothing either.
    /// </summary>
    /// <param name="type">The server's exception type, when the test wants one in the text and on the filed exception.</param>
    public static ErrorRecord RecordedRefusal(string message, string type = "")
    {
        var built = new Exception($"|{type}|{message}");
        built.Data[ExchangeServiceBase.ServerExceptionDataKey] = new PSObject(new { ClassName = type, Message = message });
        return new ErrorRecord(built, AnsweredErrorId, ErrorCategory.NotSpecified, null);
    }

    /// <summary>
    /// One of those records for a test that throws it from C# - out of <see cref="AtCall"/>, say - where a record cannot
    /// be thrown: the exception PowerShell throws a record under, carrying it, its message the record's own.
    /// </summary>
    public static RuntimeException Thrown(ErrorRecord record) => new(record.Exception.Message, null, record);

    /// <summary>
    /// Command name (<c>Set-Mailbox</c>, <c>Remove-MailboxFolderPermission</c>) to anything: that stand-in records its call
    /// and suppresses an error of a cmdlet it runs in its own body, so the call is flagged as having errors whatever the
    /// caller's <c>-ErrorAction</c>, with nothing thrown and no record left. In its own body because that is where
    /// PowerShell sets the flag: the same suppressed error one function further down does not (measured on this SDK).
    /// </summary>
    public Hashtable Flagged { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The users who hold an entry on a calendar folder when the stand-ins first see it: <c>Default</c> and
    /// <c>Anonymous</c>, which every folder has, and one previous editor, unless a test changes them. From then on each
    /// folder is kept as Exchange keeps one (<see cref="FolderPermissionFolders"/>): <c>Get-MailboxFolderPermission</c>
    /// answers the entries it holds; <c>Set-</c> takes a change for a user who holds one and answers any other user that
    /// there is no existing entry; <c>Add-</c> gives a user an entry and answers one who holds one that it exists;
    /// <c>Remove-</c> takes an entry away and answers a user who holds none that there is none. Each of those answers
    /// comes in the one shape recorded from production (<see cref="RecordedRefusal"/>).
    /// </summary>
    public IList FolderPermissionUsers { get; } = ArrayList.Synchronized(new ArrayList { "Default", "Anonymous", "previous.editor@contoso.test" });

    /// <summary>
    /// Gives <paramref name="user"/> an entry on every calendar folder the stand-ins first see, as
    /// <see cref="FolderPermissionUsers"/> lists one - under the name, and under each identity a command names that
    /// user by in its place: the recipient Exchange Online answers an undescribed name as
    /// (<see cref="UndescribedRecipient"/>), and whatever else a test gives - a described recipient's GUID, the
    /// objectGUID of the account bound for them on-premises, a SID.
    /// </summary>
    public void HoldsACalendarEntry(string user, params string[] alsoNamedBy)
    {
        FolderPermissionUsers.Add(user);
        FolderPermissionUsers.Add(UndescribedRecipient(user));
        foreach (var identity in alsoNamedBy)
            FolderPermissionUsers.Add(identity);
    }

    /// <summary>
    /// Folder identity, as the commands name it, to that calendar folder as the stand-ins keep it once a command has
    /// named it: its <c>Users</c>, who hold an entry, in the order they were given one, and its <c>Rights</c>, user to
    /// access rights. Read through <see cref="FolderPermissionEntries"/>.
    /// </summary>
    public Hashtable FolderPermissionFolders { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The entries a calendar folder holds, each with its rights, in the order they were given: the folder named
    /// <paramref name="identity"/>, or the one folder the commands have named when none is given.
    /// </summary>
    public IReadOnlyList<(string User, string Rights)> FolderPermissionEntries(string? identity = null)
    {
        static object? Unwrapped(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;
        var folder = (IDictionary)Unwrapped(identity is null ? FolderPermissionFolders.Values.Cast<object>().Single() : FolderPermissionFolders[identity])!;
        var rights = (IDictionary)Unwrapped(folder["Rights"])!;
        return ((IEnumerable)Unwrapped(folder["Users"])!).Cast<object>()
            .Select(user => Unwrapped(user)!.ToString()!)
            .Select(user => (user, Unwrapped(rights[user])?.ToString() ?? "None"))
            .ToList();
    }

    /// <summary>
    /// User to the name Exchange's answers quote for that user, where it is not the identity the command was given: a
    /// group asked for by its address and answered about by its display name. A user not listed is quoted as sent.
    /// </summary>
    public Hashtable FolderPermissionDisplayNames { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// "<c>&lt;command&gt;|&lt;user&gt;</c>" to an error message: that folder permission command
    /// (<c>Add-</c>/<c>Set-</c>/<c>Remove-MailboxFolderPermission</c>, or <c>Get-MailboxFolderPermission -User</c>) is
    /// refused for that user alone, as <see cref="Refusals"/> refuses a command for every user. A value that is not
    /// text - an error record, an exception - is thrown as it is, as <see cref="Failures"/> throws one for every user.
    /// Either way the folder is left as it was.
    /// </summary>
    public Hashtable FolderPermissionRefusals { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Users who hold no entry on a calendar folder when the stand-ins first see it, whatever
    /// <see cref="FolderPermissionUsers"/> says: a test's way of taking one user's entry away. The stand-in
    /// <c>Add-MailboxFolderPermission</c> gives one an entry.
    /// </summary>
    public IList FolderPermissionsWithNoEntry { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>
    /// User to access rights: what each entry holds on a calendar folder when the stand-ins first see it. From then on
    /// the folder keeps what the stand-in <c>Set-</c> and <c>Add-MailboxFolderPermission</c> left, so that
    /// <c>Get-MailboxFolderPermission</c> reads back what a write did. A write named in <see cref="LostWrites"/>
    /// changes nothing of the folder; one named in <see cref="FailsAfterApplying"/> changes it and then fails. A user
    /// who holds an entry no write set, and none is given here, reads back as <c>None</c>.
    /// </summary>
    public Hashtable FolderPermissionRights { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// A row, when this holds one, that <c>Get-MailboxFolderPermission -User</c> answers as it is for any user who holds an
    /// entry, in place of the row the folder keeps: a test's way of handing back a row in a shape the stand-ins do not
    /// make, such as one deserialized as remoting hands it back.
    /// </summary>
    public IList FolderPermissionReadBackRow { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>
    /// Sweep item 21. Command name to warning text: that stand-in records its call, then writes the text as a warning and
    /// carries on - as Exchange answers a permission write that changed nothing.
    /// </summary>
    public Hashtable Warnings { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The Send As entries the stand-ins hold, so a read-back sees what a write did: "EXO|identity|trustee" for
    /// <c>Add-</c>/<c>Remove-</c>/<c>Get-RecipientPermission</c>, "AD|identity|user" for the <c>ADPermission</c> cmdlets,
    /// where the identity is the one the piped object carries. A test seeds one to stand for a right already in place.
    /// </summary>
    public Hashtable SendAsEntries { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Command name (<c>Add-</c>/<c>Remove-RecipientPermission</c>) to an error message: that write changes what a read
    /// sees and then throws the message - a write that was committed and whose call still failed, as a timeout does.
    /// </summary>
    public Hashtable FailsAfterApplying { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Keys of <see cref="SendAsEntries"/>' form whose read also answers a Deny entry for the grantee. No write changes it.
    /// The Deny is one written on the object itself, unless the value is <see cref="InheritedDeny"/>.
    /// </summary>
    public Hashtable SendAsDenies { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>The value of a <see cref="SendAsDenies"/> key whose Deny entry is one the object inherits.</summary>
    public const string InheritedDeny = "inherited";

    /// <summary>
    /// The value of an on-premises <see cref="SendAsDenies"/> key whose Deny, written on the account, denies full
    /// control of it and names no extended right: it carries Send As without naming it.
    /// </summary>
    public const string FullControlDeny = "full control";

    /// <summary>As <see cref="FullControlDeny"/>, for a Deny of every extended right on the account, naming none.</summary>
    public const string AllExtendedRightsDeny = "all extended rights";

    /// <summary>
    /// Keys of <see cref="SendAsEntries"/>' form whose read also answers an inherited allowing entry for the grantee -
    /// one no removal takes away. On-premises, the value <see cref="InheritedFullControl"/> makes it an inherited allow
    /// of full control of the account, naming no extended right.
    /// </summary>
    public Hashtable SendAsInherited { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>The value of an on-premises <see cref="SendAsInherited"/> key whose inherited allow is full control of the account.</summary>
    public const string InheritedFullControl = "full control";

    /// <summary>
    /// Keys of <see cref="SendAsEntries"/>' form, on-premises: the account's read also answers an allowing entry of the
    /// grantee's own that applies to the objects below the account only (<c>InheritanceType</c> <c>Descendents</c>). No
    /// write changes it.
    /// </summary>
    public Hashtable OnPremSendAsBelowOnly { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Keys of <see cref="SendAsEntries"/>' form, on-premises: the account's read also answers an allowing entry for the
    /// grantee whose row does not say whether it is inherited (no <c>IsInherited</c>). No write changes it.
    /// </summary>
    public Hashtable OnPremSendAsOfUnreportedInheritance { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Command name to anything: that permission write records its call and answers without error, and changes nothing a
    /// read-back can see - a write Exchange accepted that did not take.
    /// </summary>
    public Hashtable LostWrites { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The auto-reply each mailbox holds once a stand-in <c>Set-MailboxAutoReplyConfiguration</c> has run, by the mailbox's
    /// GUID: what a read after it shows, each message as the HTML document Exchange keeps it as. A mailbox not
    /// listed reads Disabled. A test seeds one, with <see cref="LostWrites"/> for that command, to stand for a write that
    /// was accepted and reads back as something else.
    /// </summary>
    public Hashtable AutoReplies { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Read command name (<c>Get-RecipientPermission</c>, <c>Get-ADPermission</c>) to a count: that many of its next reads
    /// answer as <see cref="StaleReadsShow"/> says instead of from <see cref="SendAsEntries"/> - a read that lags a write.
    /// </summary>
    public Hashtable StaleReads { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>Read command name to whether a stale read (<see cref="StaleReads"/>) shows the entry. Absent is "does not show".</summary>
    public Hashtable StaleReadsShow { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// What the stand-in Graph reports as each synced group's on-premises SID, by ExternalDirectoryObjectId, as
    /// <see cref="GraphSids"/> is for users: a SID, or null for "answered, none reported". A group not listed is one Graph
    /// could not be asked about - and a user's id is never answered as a group's.
    /// </summary>
    public Hashtable GraphGroupSids { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// What the on-premises stand-in <c>Get-User -Identity</c> answers, keyed by the account's objectGUID: an object whose
    /// <c>Identity</c> the <c>ADPermission</c> stand-ins bind from the pipeline. An identity not listed is not found.
    /// </summary>
    public Hashtable OnPremAccounts { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The mailboxes that live on-premises: what the stand-ins answer for in the on-premises session only, beside
    /// <see cref="Mailboxes"/>, in the shape <see cref="AddMailbox"/> builds. Exchange Online's <c>Get-Mailbox</c> does not
    /// hold them, which is what makes the location read answer "on-premises" for one.
    /// </summary>
    public Hashtable OnPremMailboxes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The identities the on-premises stand-in <c>Get-RemoteMailbox</c> answers for: an entry of the recipient's
    /// properties (<see cref="AddRemoteMailbox"/>), which <c>Set-RemoteMailbox</c> changes so a read-back sees what a
    /// write did; any other value answers the identity alone. One not listed is not found.
    /// </summary>
    public Hashtable RemoteMailboxes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The on-premises Exchange server a test service is configured with (<see cref="ConfigWithOnPremExchange"/>): a
    /// name no resolver answers. Such a service's session is the harness's (<see cref="DefineOnPremSession"/>).
    /// </summary>
    public const string OnPremServerUri = "http://onprem.invalid/PowerShell";

    /// <summary>
    /// <see cref="Config"/> with <c>OnPremExchange:ServerUri</c> set - to <paramref name="serverUri"/> as given, blank
    /// and malformed included. <see cref="Config"/> itself sets none, so a service built on it has no on-premises
    /// Exchange server to ask; one built on this must replace <c>ConnectOnPrem</c> with <see cref="DefineOnPremSession"/>.
    /// </summary>
    public IConfiguration ConfigWithOnPremExchange(string? serverUri = OnPremServerUri) =>
        new ConfigurationBuilder().AddConfiguration(Config)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OnPremExchange:ServerUri"] = serverUri }).Build();

    /// <summary>
    /// Registers a cloud mailbox as on-premises Exchange holds it - a remote mailbox - under the objectGUID of its
    /// account, with its mail tip there. Returns the entry: what <c>Get-RemoteMailbox</c> answers, and
    /// <c>Set-RemoteMailbox -MailTip</c> changes.
    /// </summary>
    public Hashtable AddRemoteMailbox(string objectGuid, string? mailTip = null)
    {
        var entry = new Hashtable
        {
            ["Guid"] = Guid.Parse(objectGuid),
            ["MailTip"] = mailTip,
            ["RecipientTypeDetails"] = "RemoteRoomMailbox",
            ["Identity"] = "OBJ:" + objectGuid,
        };
        RemoteMailboxes[objectGuid] = entry;
        return entry;
    }

    /// <summary>
    /// Registers a room whose mailbox lives on-premises under the objectGUID of its account, with its mail tip there:
    /// what the on-premises <c>Get-Mailbox</c> answers for that identity, and the on-premises <c>Set-Mailbox -MailTip</c>
    /// changes. <c>Get-RemoteMailbox</c> does not find it.
    /// </summary>
    public Hashtable AddOnPremRoomMailbox(string objectGuid, string? mailTip = null)
    {
        var entry = new Hashtable
        {
            ["Guid"] = Guid.Parse(objectGuid),
            ["MailTip"] = mailTip,
            ["RecipientTypeDetails"] = "RoomMailbox",
            ["Identity"] = "OBJ:" + objectGuid,
            ["CalendarFolder"] = "Calendar",
        };
        OnPremMailboxes[objectGuid] = entry;
        return entry;
    }

    /// <summary>
    /// What the on-premises mail tip stand-ins keep and are told: for each identity written, that it was and its tip
    /// before the write; and the read-back knobs below.
    /// </summary>
    public Hashtable OnPremMailTipKnobs { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Once a mail tip has been written on-premises for a recipient, reading that recipient there fails with this - a
    /// read-back that cannot be made; a read before the write is unaffected. Null, the default, fails nothing.
    /// </summary>
    public string? MailTipReadBackFailure
    {
        get => (string?)OnPremMailTipKnobs["ReadBackFailure"];
        set => OnPremMailTipKnobs["ReadBackFailure"] = value;
    }

    /// <summary>
    /// That many on-premises reads of a recipient after its mail tip was written answer the tip as it was before the
    /// write: a read-back answered before the write shows. None unless a test says so.
    /// </summary>
    public int MailTipReadBacksBehind
    {
        get => OnPremMailTipKnobs["ReadBacksBehind"] is int behind ? behind : 0;
        set => OnPremMailTipKnobs["ReadBacksBehind"] = value;
    }

    /// <summary>
    /// The on-premises stand-in reads of a recipient answer with this as its <c>Guid</c>: another recipient answering
    /// for the identity asked. Null, the default, answers as the recipient asked for.
    /// </summary>
    public string? OnPremRecipientAnswersAs
    {
        get => (string?)OnPremMailTipKnobs["AnswersAs"];
        set => OnPremMailTipKnobs["AnswersAs"] = value;
    }

    /// <summary>
    /// The on-premises stand-ins keep a mail tip they are sent as Exchange keeps one: wrapped in <c>html</c> and
    /// <c>body</c> tags, on lines of their own. Unset, the default, they keep the text as sent.
    /// </summary>
    public bool OnPremKeepsMailTipAsHtml
    {
        get => OnPremMailTipKnobs["KeepsHtml"] is true;
        set => OnPremMailTipKnobs["KeepsHtml"] = value;
    }

    /// <summary>The on-premises stand-in reads of a recipient answer twice: two recipients for one identity.</summary>
    public bool OnPremRecipientAnswersTwice
    {
        get => OnPremMailTipKnobs["AnswersTwice"] is true;
        set => OnPremMailTipKnobs["AnswersTwice"] = value;
    }

    /// <summary>
    /// When set, on-premises Exchange finds a remote mailbox only when it is asked through this domain controller
    /// (<c>-DomainController</c>): a recipient in a domain the session's own recipient scope does not search.
    /// </summary>
    public string? OnPremRecipientNeedsDomainController
    {
        get => (string?)OnPremMailTipKnobs["NeedsDomainController"];
        set => OnPremMailTipKnobs["NeedsDomainController"] = value;
    }

    /// <summary>An on-premises read made after a recipient's mail tip was written answers it without its mail tip property.</summary>
    public bool OnPremReadBackOmitsMailTip
    {
        get => OnPremMailTipKnobs["ReadBackOmitsMailTip"] is true;
        set => OnPremMailTipKnobs["ReadBackOmitsMailTip"] = value;
    }

    /// <summary>
    /// An on-premises read that names no domain controller answers a recipient's mail tip as it was before the write:
    /// it is answered by a controller the write has not reached. A read that names one is answered by that one.
    /// </summary>
    public bool OnPremUnpinnedReadsLag
    {
        get => OnPremMailTipKnobs["UnpinnedReadsLag"] is true;
        set => OnPremMailTipKnobs["UnpinnedReadsLag"] = value;
    }

    /// <summary>Registers a mailbox that lives on-premises under its GUID and its primary address (<see cref="OnPremMailboxes"/>).</summary>
    public void AddOnPremMailbox(string primary, Guid exchangeGuid, string calendarFolder = "Calendar")
    {
        var entry = new Hashtable
        {
            ["PrimarySmtpAddress"] = primary,
            ["ExchangeGuid"] = exchangeGuid,
            ["RecipientTypeDetails"] = "UserMailbox",
            ["DisplayName"] = primary,
            ["Identity"] = "OBJ:" + primary,
            ["CalendarFolder"] = calendarFolder,
        };
        OnPremMailboxes[exchangeGuid.ToString("D")] = entry;
        OnPremMailboxes[primary] = entry;
    }

    /// <summary>
    /// Registers a recipient that is not a mailbox the tests write to - a grantee - under Exchange's own GUID for it, its
    /// primary address and every alias given, so the stand-in <c>Get-Recipient</c> answers any of them with its <c>Guid</c>.
    /// An alias registered later on a different recipient is how a test makes a typed name come to mean someone else.
    /// </summary>
    public void AddRecipient(string primary, Guid recipientGuid, params string[] aliases)
    {
        var entry = new Hashtable { ["PrimarySmtpAddress"] = primary, ["Guid"] = recipientGuid, ["Identity"] = "OBJ:" + primary };
        Mailboxes[recipientGuid.ToString("D")] = entry;
        Mailboxes[primary] = entry;
        foreach (var alias in aliases)
            Mailboxes[alias] = entry;
    }

    /// <summary>
    /// Makes <paramref name="name"/> an identity the stand-in <c>Get-Recipient</c> answers with every one of
    /// <paramref name="recipients"/>: a name several recipients share. Each is registered as <see cref="AddRecipient"/> registers one.
    /// </summary>
    public void RecipientsShare(string name, params (string Primary, Guid RecipientGuid)[] recipients)
    {
        foreach (var (primary, guid) in recipients)
            AddRecipient(primary, guid);
        Mailboxes[name] = recipients.Select(recipient => Mailboxes[recipient.RecipientGuid.ToString("D")]).ToArray();
    }

    /// <summary>Registers an on-premises account under <paramref name="objectGuid"/>; returns the identity its entries are keyed by.</summary>
    public string AddOnPremAccount(string objectGuid)
    {
        OnPremAccounts[objectGuid] = new Hashtable { ["Identity"] = "AD:" + objectGuid, ["Guid"] = objectGuid };
        return "AD:" + objectGuid;
    }

    /// <summary>
    /// aud-a70 (14). On-premises commands whose session breaks once they are sent: the stand-in Invoke-Command runs a script
    /// naming a key - the command takes - and then writes a remoting transport failure with the value as its message, as a
    /// session that broke before its answer came back does. The message carries none of the words a connection error is read
    /// by, so only the failure's type can say what it is.
    /// </summary>
    public Hashtable OnPremTransportFailures { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2s. <see cref="Failures"/> for the directory stand-ins, once a <c>Set-Place</c> has been called: the same keys and
    /// the same failure, made only by a call after one - the on-prem room-list add's steps, not its preflight's, which
    /// come before it.
    /// </summary>
    public Hashtable FailuresAfterSetPlace { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2s. The key, in <see cref="Failures"/> or <see cref="FailuresAfterSetPlace"/>, that fails a stand-in
    /// <c>Get-ADGroup</c> read asking for the <c>member</c> attribute - the membership read - with its message, and no other
    /// read. <c>Get-ADGroup -Identity</c> fails every read by identity, so the group's re-read, which comes first.
    /// </summary>
    public const string MemberReadFailureKey = "Get-ADGroup -Properties member";

    /// <summary>
    /// The primary addresses the stand-in <c>Get-DistributionGroupMember</c> reports on any list: all of
    /// them to <c>-ResultSize Unlimited</c>, the first N to a number, and none - an error - to a read
    /// without the parameter (aud-a2h). aud-a72: and <c>Get-DynamicDistributionGroupMember</c> on any
    /// dynamic distribution group, the same way.
    /// </summary>
    public IList ListMembers { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>
    /// What the stand-in <c>Get-Place</c> and <c>Get-MailboxRegionalConfiguration</c> answer for a mailbox they find, keyed
    /// by the command: a hashtable of properties laid over the read's empty answer. Empty - the default - answers it empty,
    /// as before. A test sets one from <see cref="AtCall"/> to stand for a write that landed.
    /// </summary>
    public Hashtable ReadAnswers { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The key of a <see cref="ReadAnswers"/> entry for <c>Get-Place</c> whose value names the properties the answer
    /// leaves out altogether - not empty, absent.
    /// </summary>
    public const string OmittedProperties = "__Omitted";

    /// <summary>
    /// Exchange Online's default page for <c>Get-DistributionGroupMember</c>: the most members a read
    /// without <c>-ResultSize</c> returns. A test list one longer has a member only the whole list shows.
    /// </summary>
    public const int ExchangeDefaultResultSize = 1000;

    /// <summary>
    /// What the stand-in <c>Get-DistributionGroup</c> reports as <c>IsDirSynced</c>, by list name: a
    /// bool, or null to leave the property out. A list not named here reports False - a cloud list.
    /// </summary>
    public Hashtable ListSyncState { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2k. The <c>PrimarySmtpAddress</c> of a list <see cref="ListAddresses"/> does not name, and
    /// the <c>mail</c> of a group <see cref="DirectoryGroupAttributes"/> does not name: so, unless a test
    /// says otherwise, every list's on-prem group is every stand-in group - the shape the tests written
    /// before aud-a2k assume.
    /// </summary>
    public const string DefaultListAddress = "list@contoso.test";

    /// <summary>
    /// aud-a2k. What the stand-in <c>Get-DistributionGroup</c> reports as <c>PrimarySmtpAddress</c>, by
    /// list name: an address (an empty or blank one included), or null to leave the property out.
    /// </summary>
    public Hashtable ListAddresses { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>aud-a2m. The <c>Guid</c> the stand-in <c>Get-DistributionGroup</c> reports for a list <see cref="ListGuids"/> does not name.</summary>
    public const string DefaultListGuid = "21212121-2121-4121-8121-212121212121";

    /// <summary>
    /// aud-a2m. What the stand-in <c>Get-DistributionGroup</c> reports as <c>Guid</c>, by list name: a GUID,
    /// any other string (reported as given, as a malformed value would be), or null to leave the property out.
    /// </summary>
    public Hashtable ListGuids { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2m. The list names the stand-in <c>Get-DistributionGroup</c> does not find: a Building with no room list yet.
    /// aud-a2ac: reported as Exchange reports it, an error of category <c>ObjectNotFound</c> - the one failure the service
    /// takes for an answer (<c>ExchangeServiceBase.IsNotFound</c>).
    /// </summary>
    public IList MissingLists { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>
    /// kd-89. List names the stand-in <c>Get-DistributionGroup</c> does not find, reported as this tenant's Exchange Online
    /// module reports a not-found: Exchange's sentence as bare text over a plain exception, no category, written and then
    /// rethrown (<c>throw $_</c>). Each name maps to the object the sentence names - the list itself, or another object.
    /// </summary>
    public Hashtable MissingListsInBareText { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2ac. The list names the stand-in <c>Get-DistributionGroup</c> refuses as matching several recipients, the way
    /// Exchange refuses an ambiguous <c>-Identity</c>: an error that is not a not-found, so it is never read as absence.
    /// </summary>
    public IList AmbiguousLists { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>
    /// aud-a2ac. The list names the stand-in <c>Get-DistributionGroup</c> answers TWICE - the defensive half of the same
    /// rule: two answers are not one list, whatever Exchange would really do with such an identity.
    /// </summary>
    public IList ListsAnsweringTwice { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>aud-a2m. The <c>Guid</c> of the group the stand-in <c>New-DistributionGroup</c> returns unless a test changes <see cref="CreatedListGuid"/>.</summary>
    public const string DefaultCreatedListGuid = "31313131-3131-4131-8131-313131313131";

    /// <summary>
    /// aud-a2m. The <c>Guid</c> of the group the stand-in <c>New-DistributionGroup</c> returns, as
    /// <see cref="ListGuids"/> reports one; null returns the group without it. Read when an Exchange runspace opens.
    /// </summary>
    public string? CreatedListGuid { get; set; } = DefaultCreatedListGuid;

    /// <summary>
    /// aud-a2m. A list name that a second recipient also answers to, and that recipient's <c>Guid</c>: the
    /// stand-in <c>Get-DistributionGroupMember</c> and <c>Add-DistributionGroupMember</c> refuse that name as
    /// ambiguous, as Exchange refuses an identity matching more than one object. Every other identity -
    /// the list's <c>Guid</c> included - is answered as the list.
    /// </summary>
    public Hashtable ListNamesakes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2k. The attributes a stand-in group search is matched against, by objectGUID - set through
    /// <see cref="SetDirectoryGroupAttributes"/>. A group named here has exactly those attributes; one
    /// not named has <c>mail</c> <see cref="DefaultListAddress"/> and its CN, <c>Group &lt;objectGUID&gt;</c>,
    /// as both <c>displayName</c> and <c>name</c>.
    /// </summary>
    public Hashtable DirectoryGroupAttributes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>aud-a2k. Gives the group <paramref name="objectGuid"/> exactly these attributes; a null one is absent, as an unset attribute is in Active Directory.</summary>
    public void SetDirectoryGroupAttributes(string objectGuid, string? mail, string? displayName, string? name)
    {
        var attributes = new Hashtable(StringComparer.OrdinalIgnoreCase);
        if (mail is not null)
            attributes["mail"] = mail;
        if (displayName is not null)
            attributes["displayName"] = displayName;
        if (name is not null)
            attributes["name"] = name;
        DirectoryGroupAttributes[objectGuid] = attributes;
    }

    /// <summary>
    /// aud-a2z. The <c>mail</c> a stand-in <c>Get-ADGroup -Identity</c> answers, when asked for it, for a group by
    /// objectGUID: its own domain moved on from the address the catalog search still matches it by. A group not named here
    /// answers the mail the search matches (<see cref="DirectoryGroupAttributes"/>); a null value answers none.
    /// </summary>
    public Hashtable DirectoryGroupMailInItsDomain { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>The objectGUID of the one group the stand-in <c>Get-ADGroup</c> search returns unless a test changes it.</summary>
    public const string DefaultDirectoryGroupGuid = "99999999-9999-9999-9999-999999999999";

    /// <summary>
    /// The objectGUIDs of the stand-in directory's groups: one unless a test changes it. A
    /// <c>Get-ADGroup</c> search returns every one of them in a domain the call reaches (aud-a2j:
    /// <see cref="DirectoryGroupDomains"/> places each) whose attributes its filter matches (aud-a2k:
    /// <see cref="DirectoryGroupAttributes"/>).
    /// </summary>
    public IList DirectoryGroupGuids { get; } = ArrayList.Synchronized(new ArrayList { DefaultDirectoryGroupGuid });

    /// <summary>
    /// The stand-in forest's default domain, as the DC part of a DN: the one a directory call reaches
    /// with no <c>-Server</c>, and where a group lives unless <see cref="DirectoryGroupDomains"/> says
    /// otherwise. To the stand-in <c>Get-ADGroupMember</c> a member DN outside it is a member in another
    /// domain (aud-a2i).
    /// </summary>
    public const string DirectoryDomainDn = "DC=contoso,DC=test";

    /// <summary>
    /// aud-a2j. The forest's other domain - the a2i fixtures' "another domain". A group placed in it is
    /// reached only through the global catalog or by this domain's own DNS name, <c>fabrikam.test</c>.
    /// </summary>
    public const string OtherDirectoryDomainDn = "DC=fabrikam,DC=test";

    /// <summary>aud-a2j. Every domain of the stand-in forest, by DN: what a domain's DNS name in <c>-Server</c> is matched against.</summary>
    public IList DirectoryDomains { get; } = ArrayList.Synchronized(new ArrayList { DirectoryDomainDn, OtherDirectoryDomainDn });

    /// <summary>aud-a2j. The domain DN a group's objectGUID lives in; a group not named here is in <see cref="DirectoryDomainDn"/>.</summary>
    public Hashtable DirectoryGroupDomains { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>A stand-in group's DN from its objectGUID and its domain: what the stand-in <c>Get-ADGroup</c> reports as DistinguishedName.</summary>
    public const string DirectoryGroupDnFormat = "CN=Group {0},OU=Groups,{1}";

    /// <summary>The DN of the stand-in group whose objectGUID is <paramref name="objectGuid"/>, in the default domain.</summary>
    public static string DirectoryGroupDn(string objectGuid) => DirectoryGroupDn(objectGuid, DirectoryDomainDn);

    /// <summary>The DN of the stand-in group whose objectGUID is <paramref name="objectGuid"/>, in <paramref name="domainDn"/>.</summary>
    public static string DirectoryGroupDn(string objectGuid, string domainDn) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, DirectoryGroupDnFormat, objectGuid, domainDn);

    /// <summary>aud-a2j. The host the stand-in <c>Get-ADForest</c> reports as its global catalog unless a test changes <see cref="GlobalCatalogs"/>.</summary>
    public const string GlobalCatalogHost = "gc01.contoso.test";

    /// <summary>aud-a2j. The <c>-Server</c> that reaches every domain of the stand-in forest: the catalog host on port 3268.</summary>
    public const string GlobalCatalogEndpoint = GlobalCatalogHost + ":3268";

    /// <summary>
    /// aud-a2j. What the stand-in <c>Get-ADForest</c> reports as <c>GlobalCatalogs</c>: one host unless
    /// a test clears it (no catalog) or adds a blank one - the empty host that once produced the bare
    /// <c>:3268</c>. <c>Failures['Get-ADForest']</c> fails the read itself.
    /// </summary>
    public IList GlobalCatalogs { get; } = ArrayList.Synchronized(new ArrayList { GlobalCatalogHost });

    /// <summary>
    /// The member DNs on the stand-in group's linked <c>member</c> attribute - what
    /// <c>Get-ADGroup -Properties member</c> returns, and what the stand-in <c>Get-ADGroupMember</c>
    /// resolves against <see cref="DirectoryObjects"/>: none unless a test adds them (aud-a2i), or the
    /// stand-in <c>Set-ADGroup</c> does (aud-a2l). One list for every stand-in group.
    /// </summary>
    public IList DirectoryGroupMembers { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>
    /// What the stand-in <c>Get-ADGroup -Identity</c> answers as ObjectGUID, by the identity asked: a
    /// test's way of making Active Directory answer with another object. An identity not named here
    /// answers as its own group.
    /// </summary>
    public Hashtable DirectoryGroupReadBack { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2j. The same, for a read that asks for the <c>member</c> attribute only - the membership
    /// read - and taken before <see cref="DirectoryGroupReadBack"/>. Since the re-read of the group in
    /// its own domain comes first, this is how a test reaches the membership read's own objectGUID
    /// check: the group answers as itself to the re-read and as another object to the read after it.
    /// </summary>
    public Hashtable DirectoryGroupMemberReadBack { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a2l. The text of Active Directory's refusal of a member-attribute add for a DN the group already
    /// holds: the Win32 1378 text, one of the forms <c>ConferenceRoomService.IsDuplicateMemberValue</c>
    /// recognizes (which form the real cmdlet reports is not established - no directory is probed). Since
    /// aud-a2n the message of the coded refusal the stand-in raises (<see cref="DuplicateMemberValueRefusal"/>),
    /// and, as a <see cref="Failures"/> entry, the refusal with no code at all.
    /// </summary>
    public const string DuplicateMemberValueError = "The specified account name is already a member of the group.";

    /// <summary>
    /// aud-a2n. What the stand-in <c>Set-ADGroup</c> raises for a DN the group already holds, through
    /// <c>Write-Error -Exception</c> - so under <c>-ErrorAction Stop</c> it sits in the thrown exception's error
    /// record, not in its <c>InnerException</c>: unless a test replaces it, a directory exception with the
    /// 1378 code and text (<c>ERROR_MEMBER_IN_ALIAS</c>; which code the real module raises is not established -
    /// no directory is probed). Read when a directory runspace opens.
    /// </summary>
    public Exception DuplicateMemberValueRefusal { get; set; } =
        new Microsoft.ActiveDirectory.Management.ADException(DuplicateMemberValueError, 1378);

    /// <summary>
    /// aud-a2n. The stand-in <c>Set-ADGroup</c> applies the add and then throws this (a message, or an exception
    /// as it is) - the write that committed and then failed, a timeout after the server took it. Null, the
    /// default, throws nothing. Read when a directory runspace opens.
    /// </summary>
    public object? SetAdGroupFailsAfterApplying { get; set; }

    /// <summary>
    /// aud-a2n. Once a <c>Set-ADGroup</c> has been called, every read of a group's <c>member</c> attribute fails
    /// with this message: a read-back that cannot be made, the reads before the write unaffected. Null, the
    /// default, fails nothing. Read when a directory runspace opens.
    /// </summary>
    public string? MemberReadBackFailure { get; set; }

    /// <summary>
    /// aud-a2o. After the add, the stand-in <c>Set-ADGroup</c> reports this as an error that <c>-ErrorAction Stop</c>
    /// does not throw - written with its own <c>-ErrorAction Continue</c> - and carries on: an error reported without
    /// a throw, which a cmdlet's own error under <c>-ErrorAction Stop</c> is not, so that the service can be shown to
    /// leave it unread. Null, the default, reports nothing. Read when a directory runspace opens.
    /// </summary>
    public string? SetAdGroupReportsErrorWithoutThrowing { get; set; }

    /// <summary>
    /// aud-a2l. The stand-in <c>Set-ADGroup</c> reports success and changes nothing - the write a domain
    /// controller dropped without saying, which only a read-back can catch. Read when a directory runspace
    /// opens.
    /// </summary>
    public bool SetAdGroupChangesNothing { get; set; }

    /// <summary>
    /// aud-a2p. The stand-in <c>Set-ADUser</c> reports success and changes nothing - the City/State/Country write a
    /// domain controller dropped without saying, which only a read-back can catch. Read when a directory runspace opens.
    /// </summary>
    public bool SetAdUserChangesNothing { get; set; }

    /// <summary>
    /// aud-a2p. After applying its <c>-Replace</c>, the stand-in <c>Set-ADUser</c> reports this as an error that
    /// <c>-ErrorAction Stop</c> does not throw - written with its own <c>-ErrorAction Continue</c> - and carries on:
    /// aud-a2o's knob, on this write, so that the service can be shown to leave it unread. Null, the default, reports
    /// nothing. Read when a directory runspace opens.
    /// </summary>
    public string? SetAdUserReportsErrorWithoutThrowing { get; set; }

    /// <summary>
    /// aud-a2p. Once a <c>Set-ADUser</c> has been called, a <c>Get-ADUser</c> asking for <c>-Properties</c> - the
    /// read-back - fails with this message; a read before any write, or one without <c>-Properties</c> (the reads that
    /// prove the object), is unaffected. Null, the default, fails nothing. Read when a directory runspace opens.
    /// </summary>
    public string? AttributeReadBackFailure { get; set; }

    /// <summary>
    /// aud-a2p. Once a <c>Set-ADUser</c> has been called, a <c>Get-ADUser</c> asking for <c>-Properties</c> answers with
    /// this objectGUID - another object answering the read-back; the reads that prove the object are unaffected. Null,
    /// the default, answers as the object asked for. Read when a directory runspace opens.
    /// </summary>
    public string? AttributeReadBackAnswersAs { get; set; }

    /// <summary>
    /// aud-a2q. A <c>-Server</c> value the stand-in <c>Get-ADUser</c> and <c>Set-ADUser</c> refuse every call sent to, with the
    /// message given: a domain this host reaches through the default domain controller - a call with no <c>-Server</c> is
    /// untouched - but not by its DNS name, or one the module credential cannot use there. A <c>-Server</c> the stand-in
    /// forest does not have at all both refuse as "Unable to contact the server".
    /// </summary>
    public Hashtable DirectoryServerFailures { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The host the stand-in <c>Get-ADDomainController -Discover</c> names for a domain a test does not list in
    /// <see cref="DomainControllers"/>: <c>dc1.</c> and the domain's DNS name.
    /// </summary>
    public static string DomainController(string domainName) => "dc1." + domainName;

    /// <summary>
    /// What the stand-in <c>Get-ADDomainController -Discover</c> names for a domain, by the domain's DNS name: a host, or
    /// null for a locator that answers with no host. A domain of the forest not listed answers <see cref="DomainController"/>;
    /// a domain the forest does not have is not found. A host named here is a <c>-Server</c> that reaches its domain.
    /// <c>Failures['Get-ADDomainController']</c> fails the discovery itself.
    /// </summary>
    public Hashtable DomainControllers { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// What the stand-in <c>Get-ADDomainController -Discover -ForceDiscover</c> names for a domain, by the domain's DNS
    /// name: another host, or null for a fresh discovery that answers with no host. A domain not listed answers a forced
    /// discovery as it answers any other - the same controller again. A host named here is a <c>-Server</c> that reaches
    /// its domain.
    /// </summary>
    public Hashtable RediscoveredDomainControllers { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The <c>-Server</c> values whose stand-in <c>Get-ADRootDSE</c> carries the read-only domain controller capability
    /// in <c>supportedCapabilities</c>: a controller that answers every read and takes no write.
    /// </summary>
    public IList ReadOnlyDomainControllers { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>
    /// The stand-in <c>Get-ADDomainController -Discover</c> answers <c>HostName</c> as a plain string. Unset, the default,
    /// it answers as the real cmdlet's discovery does: a collection holding the name. Read when a directory runspace opens.
    /// </summary>
    public bool DomainControllerHostNameAsString { get; set; }

    /// <summary>
    /// A read-back sent to a domain's DNS name - any <c>-Server</c> that is not one controller - is answered by a controller
    /// the write has not reached yet: it shows the object as it was before the last <c>Set-ADUser</c>. A read-back sent to
    /// the controller that took the write is unaffected. Read when a directory runspace opens.
    /// </summary>
    public bool DomainNameReadsLag { get; set; }

    /// <summary>
    /// aud-a2q. The stand-in <c>Set-ADUser</c> applies its <c>-Replace</c> and then throws this (a message, or an exception as
    /// it is) - the write that committed and then failed, a timeout after the server took it. Null, the default, throws
    /// nothing. Read when a directory runspace opens.
    /// </summary>
    public object? SetAdUserFailsAfterApplying { get; set; }

    /// <summary>
    /// aud-a2q. Once a <c>Set-Place</c> has been called, opening a directory runspace throws this: the City/State/Country
    /// write's runspace fails, the preflight's - opened before <c>Set-Place</c> - does not. Null, the default, fails nothing.
    /// </summary>
    public string? DirectoryRunspaceFailureAfterSetPlace { get; set; }

    /// <summary>
    /// aud-a2q. Once a <c>Set-Place</c> has been called, the stand-in <c>Import-Module</c> throws this - the write's import,
    /// not the preflight's. Null, the default, fails nothing. Read when a directory runspace opens.
    /// </summary>
    public string? ImportModuleFailureAfterSetPlace { get; set; }

    /// <summary>
    /// aud-a2q. Once a <c>Set-Place</c> has been called, a <c>Get-ADUser -Identity</c> without <c>-Properties</c> - the read
    /// that proves the object before a write, not the read-back - throws this. Null, the default, fails nothing. Read
    /// when a directory runspace opens.
    /// </summary>
    public string? ObjectReadFailureAfterSetPlace { get; set; }

    /// <summary>
    /// aud-a2q. Once a <c>Set-Place</c> has been called, the stand-in <c>Get-ADUser</c> answers with this as the object's
    /// DistinguishedName: the object read differently after the preflight, so a write that derived its server from its
    /// own read would go elsewhere. Null, the default, changes nothing. Read when a directory runspace opens.
    /// </summary>
    public string? ObjectDnAfterSetPlace { get; set; }

    /// <summary>aud-a2r. Opening a directory runspace throws this, at any time - the first AD step's runspace fails. Null, the default, fails nothing.</summary>
    public string? DirectoryRunspaceFailure { get; set; }

    /// <summary>
    /// aud-a2r. The stand-in <c>Import-Module</c> fails with this at any time, as the real cmdlet reports a module it
    /// cannot load: a non-terminating error, thrown only by the caller's <c>-ErrorAction Stop</c>. Null, the default,
    /// fails nothing. Read when a directory runspace opens.
    /// </summary>
    public string? ImportModuleFailure { get; set; }

    /// <summary>
    /// aud-a2r. The stand-in <c>Import-Module</c> reports this as an error that <c>-ErrorAction Stop</c> does not throw -
    /// written with its own <c>-ErrorAction Continue</c> - and carries on, the module loaded. Null, the default, reports
    /// nothing. Read when a directory runspace opens.
    /// </summary>
    public string? ImportModuleReportsErrorWithoutThrowing { get; set; }

    /// <summary>
    /// aud-a2r. A <c>Get-ADUser -Identity</c> without <c>-Properties</c> - the read that proves the object - answers with
    /// this objectGUID, at any time. Null, the default, answers as the object asked for. Read when a directory runspace opens.
    /// </summary>
    public string? ObjectReadAnswersAs { get; set; }

    /// <summary>aud-a2r. The same, only once a <c>Set-Place</c> has been called. Read when a directory runspace opens.</summary>
    public string? ObjectReadAnswersAsAfterSetPlace { get; set; }

    /// <summary>
    /// aud-a2l. Another actor's add of the same DN lands just before the stand-in <c>Set-ADGroup</c>'s:
    /// the DN is put on the group first, so the write is refused as a value already there (or fails with
    /// whatever <see cref="Failures"/> names). The race codex raised. Read when a directory runspace opens.
    /// </summary>
    public bool AnotherAddLandsFirst { get; set; }

    /// <summary>
    /// The default ADWS <c>MaxGroupOrMemberEntries</c>: past this many members the real
    /// <c>Get-ADGroupMember</c> refuses the read ("The size limit for this request was exceeded"), and so
    /// does the stand-in.
    /// </summary>
    public const int AdwsMaxGroupOrMemberEntries = 5000;

    private int _connects;

    /// <summary>How many Exchange connections the pool opened - zero proves nothing was borrowed.</summary>
    public int Connects => Volatile.Read(ref _connects);

    /// <summary>aud-a43. The logon name of <see cref="Operator"/>, the signed-in operator the bulk loops are run as.</summary>
    public const string OperatorLogonName = @"CONTOSO\operator";

    /// <summary>aud-a43. <see cref="Operator"/>'s user principal name in <see cref="Forest"/>.</summary>
    public const string OperatorUpn = "operator@contoso.test";

    /// <summary>
    /// aud-a43. The directory the self-grant check reads, set on every <see cref="NothingProtectedValidator"/>: it holds
    /// <see cref="Operator"/>'s account, so a check that runs through finds who the operator is.
    /// </summary>
    public SelfGrantDirectoryStandIn Forest { get; } = new();

    /// <summary>aud-a43. The signed-in operator as the Negotiate scheme gives one: the logon name and the account SID.</summary>
    public System.Security.Claims.ClaimsPrincipal Operator { get; }

    public ExchangeWriteHarness()
    {
        Calls = ArrayList.Synchronized(new CallList(this));
        Directory.CreateDirectory(Dir);
        Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = Dir,
            ["Delinea:SecretServerUrl"] = "https://vault.invalid",
        }).Build();
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(Dir);

        var store = TestConfigStore.Create(Dir);
        var catalog = new ModuleCatalog();
        ModuleConfig = new ModuleConfigService(catalog, env, new ModuleConfigRepository(store), NullLogger<ModuleConfigService>.Instance);
        Enablement = new ModuleEnablementService(catalog, env, ModuleConfig, new ModuleEnablementRepository(store), Config,
            NullLogger<ModuleEnablementService>.Instance);
        Enablement.SaveEnablement(new Dictionary<string, bool> { [ExoConnectionPool.ConfigModuleKey] = true });
        ModuleConfig.SaveModuleConfig(ExoConnectionPool.ConfigModuleKey, new Dictionary<string, string>
        {
            [ExoConnectionPool.ConfigAppIdKey] = "11111111-1111-1111-1111-111111111111",
            [ExoConnectionPool.ConfigOrganizationKey] = "contoso.onmicrosoft.com",
            [ExoConnectionPool.ConfigCertSubjectKey] = "CN=EXO-Automation",
        });
        Jsonl = new JsonlLogService(Config, NullLogger<JsonlLogService>.Instance);
        Trace = new OperationTraceService(Config, Jsonl);
        Audit = new AuditService(Jsonl, Trace);
        Pool = new ExoConnectionPool(Config, ModuleConfig, Enablement, NullLogger<ExoConnectionPool>.Instance, Trace,
            connect: (_, generation, _) =>
            {
                Interlocked.Increment(ref _connects);
                return StandIn(generation);
            });

        var account = Forest.AddUser("operator", upn: OperatorUpn, mail: OperatorUpn, proxies: ["SMTP:" + OperatorUpn]);
        Operator = SelfGrantDirectoryStandIn.Principal(OperatorLogonName, account.Sid);
    }

    public void Dispose()
    {
        Pool.Dispose();
        try { Directory.Delete(Dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// Registers a mailbox under its GUID, its primary address and every alias given. An alias
    /// registered on a DIFFERENT mailbox is how a test makes the typed string and the validated
    /// mailbox name two objects.
    /// </summary>
    public void AddMailbox(string primary, Guid exchangeGuid, string recipientTypeDetails = "UserMailbox",
        string calendarFolder = "Calendar", params string[] aliases)
    {
        var entry = new Hashtable
        {
            ["PrimarySmtpAddress"] = primary,
            ["ExchangeGuid"] = exchangeGuid,
            ["RecipientTypeDetails"] = recipientTypeDetails,
            ["DisplayName"] = primary,
            ["Identity"] = "OBJ:" + primary,
            ["CalendarFolder"] = calendarFolder,
            // As Get-Mailbox reports a mailbox with no mail tip: the property, empty. A test gives the entry a tip to stand
            // for one a previous change left, or removes the key for a read that does not report the property.
            ["MailTip"] = null,
        };
        Mailboxes[exchangeGuid.ToString("D")] = entry;
        Mailboxes[primary] = entry;
        foreach (var alias in aliases)
            Mailboxes[alias] = entry;
    }

    /// <summary>aud-a60. The Secret ID <see cref="NothingProtectedValidator"/> stores for the protected-principal directory-read credential.</summary>
    public const int DirectoryReadSecretId = 4242;

    /// <summary>aud-a60. The account the stand-in secret store gives for <see cref="DirectoryReadSecretId"/>, as a credential names it.</summary>
    public const string DirectoryReadAccount = @"CONTOSO\svc-dirread";

    private int _directoryReadFetches;

    /// <summary>aud-a60. How many times a validator asked the stand-in secret store for the directory-read secret.</summary>
    public int DirectoryReadFetches => Volatile.Read(ref _directoryReadFetches);

    /// <summary>
    /// aud-a70 (6). The ways a grant's directory-read credential cannot be had that the path tests run: no Secret ID stored
    /// ("absent"), a secret fetch that throws ("errored"), and one that answers with a cancellation ("cancelled") - never the
    /// operator's: the self-grant check hands its fetch no token.
    /// </summary>
    public static readonly string[] DirectoryReadCredentialsWithheld = ["absent", "errored", "cancelled"];

    private bool _directoryReadSecretIdWithheld;
    private Func<Task<(string username, string password, string domain)?>>? _directoryReadSecretAnswer;

    /// <summary>
    /// aud-a70 (6). From now on no <see cref="NothingProtectedValidator"/> - made before this call or after it - can have the
    /// directory-read credential, as <paramref name="shape"/> (one of <see cref="DirectoryReadCredentialsWithheld"/>) says; the
    /// problem a refusal names for it.
    /// </summary>
    public string WithholdDirectoryReadCredential(string shape)
    {
        switch (shape)
        {
            case "absent":
                _directoryReadSecretIdWithheld = true;
                ModuleConfig.UpdateModuleValues(ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ProtectedPrincipalService.DirectoryReadSecretConfigKey] = "" });
                return PermissionValidator.DirectoryReadCredentialNotConfigured;
            case "errored":
                _directoryReadSecretAnswer = () => Task.FromException<(string username, string password, string domain)?>(
                    new InvalidOperationException("the secret store is unreachable"));
                return PermissionValidator.DirectoryReadCredentialNotRetrieved;
            case "cancelled":
                _directoryReadSecretAnswer = () => Task.FromCanceled<(string username, string password, string domain)?>(
                    new CancellationToken(canceled: true));
                return PermissionValidator.DirectoryReadCredentialNotRetrieved;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "not a way the directory-read credential is withheld");
        }
    }

    /// <summary>
    /// A real <see cref="PermissionValidator"/> with no protection configured, asking Exchange
    /// through <paramref name="resolver"/> - so the bulk loops bind each row through a real check.
    /// </summary>
    /// <remarks>
    /// aud-a60. The self-grant check reads group membership under the protected-principal directory-read credential: its
    /// Secret ID is stored here, and the validator's secret fetch is a stand-in that gives <see cref="DirectoryReadAccount"/>
    /// for it and counts each fetch - no secret store is reached - unless <see cref="WithholdDirectoryReadCredential"/> says
    /// otherwise. <paramref name="protectedPrincipalsConfig"/>, when given, is the module config the protected-principal
    /// service reads that setting from (a store that cannot be read, for one). With <paramref name="bindsInTheForest"/>, the
    /// protected-principal service's own directory reads - the binding of a grantee by the forest lookup - run in a
    /// session of <see cref="Forest"/> under the stand-in secret store's credential, as <see cref="ProtectedValidator"/>'s
    /// do; without it they have no credential to read with and answer as a lookup that could not be made.
    /// </remarks>
    public PermissionValidator NothingProtectedValidator(IIdentityResolver resolver, ModuleConfigService? protectedPrincipalsConfig = null,
        bool bindsInTheForest = true)
        => Validator(resolver, protectedPrincipalsConfig, protection: null, bindsInTheForest: bindsInTheForest);

    /// <summary>
    /// The section-access store every validator made here reads its servicer entries from - the same database a page's own
    /// servicer service reads - whose reads can be made to fail for the validator alone.
    /// </summary>
    public AttributeEditorHarness.SwitchableStore ValidatorSectionStore => _validatorSectionStore ??= new(TestConfigStore.Create(Dir));

    private AttributeEditorHarness.SwitchableStore? _validatorSectionStore;

    /// <summary>
    /// Exchange's GUID, as the stand-in <c>Get-Recipient</c> gives it, for a recipient a test did not describe: made from
    /// the address asked. What a write names such a grantee by, in place of the string typed.
    /// </summary>
    public static string UndescribedRecipient(string identity) =>
        new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(identity.ToLowerInvariant()))).ToString("D");

    /// <summary>
    /// kd-88. A real <see cref="PermissionValidator"/> with <paramref name="protection"/> configured, so the protected-principal
    /// check runs end to end: Exchange through <paramref name="resolver"/>, every directory read - the resolution's, the mailbox
    /// proof's, the group check's - in a session of <see cref="Forest"/> (searches with no server reach its own domain), and
    /// the directory-read secret from the same counting stand-in store the self-grant check uses, so
    /// <see cref="DirectoryReadFetches"/> counts every fetch of the change.
    /// </summary>
    public PermissionValidator ProtectedValidator(IIdentityResolver resolver, ProtectedPrincipalConfig protection,
        ADDirectorySearchService? directorySearch = null, Microsoft.Extensions.Logging.ILogger<ProtectedPrincipalService>? protectedPrincipalsLogger = null,
        Microsoft.Extensions.Logging.ILogger<PermissionValidator>? validatorLogger = null)
        => Validator(resolver, protectedPrincipalsConfig: null, protection, directorySearch, protectedPrincipalsLogger, validatorLogger);

    /// <summary>
    /// docs/ProtectedPrincipalIdentifiers-Plan.md C.2. What the stand-in Graph reports as each synced recipient's on-premises
    /// SID, by ExternalDirectoryObjectId, for every <see cref="ProtectedValidator"/>: a SID, or null for "answered, none
    /// reported". A recipient not listed is one Graph could not be asked about.
    /// </summary>
    public Hashtable GraphSids { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>How many times the stand-in Graph was asked for an on-premises SID.</summary>
    public int GraphSidReads => Volatile.Read(ref _graphSidReads);
    private int _graphSidReads;

    /// <summary>
    /// What the stand-in Graph says of an object's sync from on-premises, by object id: true
    /// synced, false not synced. An object not listed answers with no sync flag.
    /// </summary>
    public Hashtable GraphSyncFlags { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>The users the stand-in Graph holds by user principal name: UPN to object id. Any other UPN is a 404.</summary>
    public Hashtable GraphUsersByUpn { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>The user principal name the stand-in Graph gives with an answer by object id. An object not listed has none.</summary>
    public Hashtable GraphUpns { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// When set, the stand-in Graph cannot be searched by on-premises SID, and says this as why. Otherwise a search
    /// answers in full from <see cref="GraphSids"/> and <see cref="GraphGroupSids"/>: every object listed under the SID.
    /// </summary>
    public string? GraphSidSearchUnanswered { get; set; }

    /// <summary>The SIDs the stand-in Graph was searched by, in order.</summary>
    public List<string> GraphSidSearches { get; } = [];

    /// <summary>What each search was made among, in order: false users, true groups, null both.</summary>
    public List<bool?> GraphSidSearchKinds { get; } = [];

    private sealed class StandInSidSource(ExchangeWriteHarness harness) : IOnPremisesSidSource
    {
        public string Name => "Graph";

        public Task<DirectoryObjectsBySidAnswer> FindBySidAsync(string sid, bool? group = null)
        {
            lock (harness.GraphSidSearches)
                harness.GraphSidSearches.Add(sid);
            lock (harness.GraphSidSearchKinds)
                harness.GraphSidSearchKinds.Add(group);
            if (harness.GraphSidSearchUnanswered is { } why)
                return Task.FromResult(DirectoryObjectsBySidAnswer.NotAnswered(why));

            var found = new List<DirectoryObjectBySid>();
            foreach (var (table, groups) in new[] { (harness.GraphSids, false), (harness.GraphGroupSids, true) }.Where(kind => group is null || kind.Item2 == group))
            {
                lock (table.SyncRoot)
                {
                    foreach (DictionaryEntry entry in table)
                    {
                        if (entry.Value is string held && string.Equals(held, sid, StringComparison.OrdinalIgnoreCase))
                            found.Add(new DirectoryObjectBySid((string)entry.Key, groups));
                    }
                }
            }
            return Task.FromResult(new DirectoryObjectsBySidAnswer(true, found));
        }

        public async Task<OnPremisesSidAnswer> ReadByUserPrincipalNameAsync(string userPrincipalName)
        {
            if (harness.GraphUsersByUpn[userPrincipalName] is not string objectId)
            {
                Interlocked.Increment(ref harness._graphSidReads);
                return OnPremisesSidAnswer.NotAnswered("Graph answered 404") with { UserNotFound = true };
            }
            var answer = await ReadAsync(objectId);
            return answer.Outcome == OnPremisesSidOutcome.NotAnswered
                ? answer
                : answer with { ObjectId = objectId, UserPrincipalName = null };
        }

        public Task<OnPremisesSidAnswer> ReadGroupAsync(string externalDirectoryObjectId)
        {
            Interlocked.Increment(ref harness._graphSidReads);
            if (!harness.GraphGroupSids.ContainsKey(externalDirectoryObjectId))
                return Task.FromResult(OnPremisesSidAnswer.NotAnswered("not scripted"));
            return Task.FromResult(harness.GraphGroupSids[externalDirectoryObjectId] is string sid
                ? new OnPremisesSidAnswer(OnPremisesSidOutcome.Reported, sid, Synced: true)
                : new OnPremisesSidAnswer(OnPremisesSidOutcome.NoneReported, Synced: true));
        }

        public Task<OnPremisesSidAnswer> ReadAsync(string externalDirectoryObjectId)
        {
            Interlocked.Increment(ref harness._graphSidReads);
            if (!harness.GraphSids.ContainsKey(externalDirectoryObjectId))
                return Task.FromResult(OnPremisesSidAnswer.NotAnswered("not scripted"));
            var upn = harness.GraphUpns[externalDirectoryObjectId] as string;
            return Task.FromResult(harness.GraphSids[externalDirectoryObjectId] is string sid
                ? new OnPremisesSidAnswer(OnPremisesSidOutcome.Reported, sid, Synced: harness.GraphSyncFlags[externalDirectoryObjectId] as bool?,
                    UserPrincipalName: upn)
                : new OnPremisesSidAnswer(OnPremisesSidOutcome.NoneReported,
                    Synced: harness.GraphSyncFlags[externalDirectoryObjectId] as bool?, UserPrincipalName: upn));
        }
    }

    /// <summary>kd-88. The protected-principal service the last <see cref="ProtectedValidator"/> was built over.</summary>
    public ProtectedPrincipalService? ProtectedPrincipals { get; private set; }

    private Task<(string username, string password, string domain)?> DirectoryReadSecret(int secretId)
    {
        Interlocked.Increment(ref _directoryReadFetches);
        return _directoryReadSecretAnswer?.Invoke() ?? Task.FromResult<(string username, string password, string domain)?>(
            secretId == DirectoryReadSecretId ? ("svc-dirread", "stand-in-secret", "CONTOSO") : null);
    }

    private PermissionValidator Validator(IIdentityResolver resolver, ModuleConfigService? protectedPrincipalsConfig,
        ProtectedPrincipalConfig? protection, ADDirectorySearchService? directorySearch = null,
        Microsoft.Extensions.Logging.ILogger<ProtectedPrincipalService>? protectedPrincipalsLogger = null, Microsoft.Extensions.Logging.ILogger<PermissionValidator>? validatorLogger = null,
        bool bindsInTheForest = false)
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(Dir);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        var extLog = new ExtendedLogService(Config, env, TestConfigStore.CreateAppSettings(Dir),
            NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(httpClientFactory, TestVault.From(Config), NullLogger<DelineaService>.Instance, extLog, Trace);
        ModuleConfig.UpdateModuleValues(ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ProtectedPrincipalService.DirectoryReadSecretConfigKey] = _directoryReadSecretIdWithheld
                    ? ""
                    : DirectoryReadSecretId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        var scopeFactory = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        var scope = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScope>();
        var provider = Substitute.For<IServiceProvider>();
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(provider);
        provider.GetService(typeof(IIdentityResolver)).Returns(resolver);
        var protectedPrincipals = protection is null
            ? new ProtectedPrincipalService(env, Config, protectedPrincipalsConfig ?? ModuleConfig,
                TestConfigStore.CreateProtectedPrincipal(Dir), delinea, NullLogger<ProtectedPrincipalService>.Instance)
            : new ProtectedPrincipalService(env, Config, ModuleConfig, TestConfigStore.CreateProtectedPrincipal(Dir), delinea,
                protectedPrincipalsLogger ?? NullLogger<ProtectedPrincipalService>.Instance, scopeFactory, directorySearch)
            {
                DirectoryReadSecretFetch = DirectoryReadSecret,
                DirectoryRunspace = Forest.Open,
                OnPremisesSidSource = new StandInSidSource(this),
            };
        if (protection is not null)
        {
            protectedPrincipals.SaveConfig(protection);
            Forest.DefaultDomainDn ??= SelfGrantDirectoryStandIn.DomainDn;
            ProtectedPrincipals = protectedPrincipals;
        }
        else if (bindsInTheForest)
        {
            // Both or neither: a credential with no stand-in session would read a real directory.
            protectedPrincipals.DirectoryReadSecretFetch = DirectoryReadSecret;
            protectedPrincipals.DirectoryRunspace = Forest.Open;
        }
        var servicers = new ProtectedPrincipalServicerService(
            new SectionAccessService(Config, NullLogger<SectionAccessService>.Instance, env, new ModuleCatalog(),
                new SectionAccessRepository(ValidatorSectionStore)),
            NullLogger<ProtectedPrincipalServicerService>.Instance);
        return new PermissionValidator(Config, ModuleConfig, Pool, protectedPrincipals, servicers,
            validatorLogger ?? NullLogger<PermissionValidator>.Instance, scopeFactory)
        {
            SelfGrantDirectoryRunspace = Forest.Open,
            DirectoryReadSecretFetch = DirectoryReadSecret,
        };
    }

    /// <summary>
    /// An Exchange resolver that knows <paramref name="typed"/> as <paramref name="mailbox"/> and
    /// nobody else: every other identity, the self-grant check's included, is "no such recipient".
    /// </summary>
    /// <remarks>
    /// aud-a59. It reads no group's members unless a test sets them: <c>ReadGroupMembersAsync</c> throws for every group, so a
    /// test of a cloud-only group that forgets its members fails as a membership that could not be read, never passes as one
    /// nobody belongs to - NSubstitute's own answer, an empty list. A test that sets members for its group overrides this.
    /// </remarks>
    public static IIdentityResolver ExchangeKnows(string typed, string primary, Guid mailbox)
    {
        var resolver = Substitute.For<IIdentityResolver>();
        resolver.ResolveRecipientAsync(Arg.Any<string>()).Returns((ResolvedRecipient?)null);
        resolver.ReadGroupMembersAsync(Arg.Any<string>()).Returns(call => Task.FromException<IReadOnlyList<ExchangeGroupMember>>(
            new InvalidOperationException($"stand-in: no members were set for '{call.Arg<string>()}'")));
        resolver.ResolveRecipientAsync(typed).Returns(
            new ResolvedRecipient(primary, "ext-" + primary, "UserMailbox", ExistsOnPrem: false, ExchangeGuid: mailbox));
        return resolver;
    }

    /// <summary>A validated mailbox as the protected-principal check would hand it on.</summary>
    public static ValidatedMailbox Validated(Guid exchangeGuid, string? directoryObjectGuid = null, bool? synced = false) =>
        ValidatedMailbox.From(new ResolvedDirectoryPrincipal(
            "Test", "test", "test@contoso.test", null, "test@contoso.test", null, directoryObjectGuid, null,
            ExchangeGuid: exchangeGuid, ExistsOnPrem: synced))!;

    public IReadOnlyList<Hashtable> CallsTo(string command) =>
        Calls.Cast<Hashtable>().Where(c => (string)c["__Command"]! == command).ToList();

    public IReadOnlyList<string> Commands => Calls.Cast<Hashtable>().Select(c => (string)c["__Command"]!).ToList();

    /// <summary>The commands that change something - every recorded call that is not a read.</summary>
    public IReadOnlyList<string> Writes => Commands.Where(c => !c.StartsWith("Get-", StringComparison.Ordinal)
        && c is not "Invoke-Command" and not "Import-Module").ToList();

    public static object? Bound(Hashtable call, string parameter) =>
        call[parameter] is PSObject wrapped ? wrapped.BaseObject : call[parameter];

    /// <summary>
    /// aud-a2j. The member DN a <c>Set-ADGroup -Add @{ member = ... }</c> call added - how the on-prem
    /// room-list add now writes - or null when the call added none.
    /// </summary>
    public static string? AddedMember(Hashtable call) =>
        Bound(call, "Add") is IDictionary add && add["member"] is { } member
            ? (member is PSObject wrapped ? wrapped.BaseObject : member).ToString()
            : null;

    /// <summary>The <paramref name="index"/>-th argument an <c>Invoke-Command</c> sent to the remote script.</summary>
    public static string? Argument(Hashtable call, int index)
    {
        var item = Bound(call, "ArgumentList") switch
        {
            IList list when list.Count > index => list[index],
            _ => null,
        };
        return (item is PSObject wrapped ? wrapped.BaseObject : item)?.ToString();
    }

    /// <summary>The <c>operation.complete</c> record of the trace operation an audit row was written under.</summary>
    public JsonElement CompletionOf(JsonElement auditRow)
    {
        var operationId = auditRow.GetProperty("operationId").GetString();
        return Assert.Single(Completions(), e => e.GetProperty("operationId").GetString() == operationId);
    }

    /// <summary>Every <c>operation.complete</c> record of the trace, oldest first.</summary>
    public List<JsonElement> Completions()
    {
        var completions = new List<JsonElement>();
        foreach (var path in Jsonl.GetTraceLogPaths(DateTime.Now).Where(File.Exists))
        {
            foreach (var line in File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.GetProperty("eventType").GetString() == "operation.complete")
                    completions.Add(document.RootElement.Clone());
            }
        }

        return completions;
    }

    public List<JsonElement> AuditRows()
    {
        var rows = new List<JsonElement>();
        foreach (var path in Jsonl.GetAuditLogPaths(DateTime.Now).Where(File.Exists))
        {
            foreach (var line in File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("eventType", out var type) && type.GetString() == "audit")
                    rows.Add(document.RootElement.Clone());
            }
        }
        return rows;
    }

    /// <summary>
    /// What an on-prem <c>ConnectOnPrem</c> override does: defines the stand-ins in the service's own
    /// runspace, an <c>Invoke-Command</c> that records the script and its arguments and then runs it
    /// locally against them, and a marker session.
    /// </summary>
    public void DefineOnPremSession(PowerShell ps)
    {
        Define(ps.Runspace, StandIns + OnPremStandIns);
        ps.Runspace.SessionStateProxy.SetVariable("OnPremSide", true);
        ps.Runspace.SessionStateProxy.SetVariable("onpremSession", "stand-in-session");
    }

    /// <summary>What a Conference Rooms directory-runspace override returns: AD stand-ins, opened.</summary>
    public Runspace OpenDirectoryRunspace()
    {
        // aud-a2q. The runspace of an AD step after Set-Place - the City/State/Country write's - cannot be opened.
        if (DirectoryRunspaceFailureAfterSetPlace is { } failure && CallsTo("Set-Place").Count > 0)
            throw new InvalidOperationException(failure);
        // aud-a2r. Any directory runspace, the preflight's included: the first AD step's fails.
        if (DirectoryRunspaceFailure is { } anyTime)
            throw new InvalidOperationException(anyTime);
        var rs = RunspaceFactory.CreateRunspace();
        rs.Open();
        Define(rs, DirectoryStandIns);
        Interlocked.Increment(ref _directoryRunspacesOpened);
        lock (_directoryRunspaces)
            _directoryRunspaces.Add(rs);
        return rs;
    }

    /// <summary>The Exchange stand-ins, opened - what the pool's connect seam hands out; also for testing a stand-in itself.</summary>
    public Runspace OpenExchangeRunspace()
    {
        var rs = RunspaceFactory.CreateRunspace();
        rs.Open();
        Define(rs, StandIns);
        return rs;
    }

    private PooledRunspace StandIn(long generation)
    {
        var rs = OpenExchangeRunspace();
        var ps = PowerShell.Create();
        ps.Runspace = rs;
        return new PooledRunspace(rs, ps, generation, "stand-in");
    }

    private void Define(Runspace rs, string definitions)
    {
        rs.SessionStateProxy.SetVariable("Calls", Calls);
        rs.SessionStateProxy.SetVariable("Mailboxes", Mailboxes);
        rs.SessionStateProxy.SetVariable("DirectoryObjects", DirectoryObjects);
        rs.SessionStateProxy.SetVariable("Failures", Failures);
        rs.SessionStateProxy.SetVariable("Refusals", Refusals);
        rs.SessionStateProxy.SetVariable("AnsweredErrorId", AnsweredErrorId);
        rs.SessionStateProxy.SetVariable("Flagged", Flagged);
        rs.SessionStateProxy.SetVariable("Warnings", Warnings);
        rs.SessionStateProxy.SetVariable("FolderPermissionUsers", FolderPermissionUsers);
        rs.SessionStateProxy.SetVariable("FolderPermissionRefusals", FolderPermissionRefusals);
        rs.SessionStateProxy.SetVariable("FolderPermissionsWithNoEntry", FolderPermissionsWithNoEntry);
        rs.SessionStateProxy.SetVariable("FolderPermissionRights", FolderPermissionRights);
        rs.SessionStateProxy.SetVariable("FolderPermissionReadBackRow", FolderPermissionReadBackRow);
        rs.SessionStateProxy.SetVariable("FolderPermissionDisplayNames", FolderPermissionDisplayNames);
        rs.SessionStateProxy.SetVariable("FolderPermissionFolders", FolderPermissionFolders);
        rs.SessionStateProxy.SetVariable("NewRecordedRefusal", new Func<string, ErrorRecord>(message => RecordedRefusal(message)));
        rs.SessionStateProxy.SetVariable("SendAsEntries", SendAsEntries);
        rs.SessionStateProxy.SetVariable("LostWrites", LostWrites);
        rs.SessionStateProxy.SetVariable("AutoReplies", AutoReplies);
        rs.SessionStateProxy.SetVariable("SendAsDenies", SendAsDenies);
        rs.SessionStateProxy.SetVariable("FailsAfterApplying", FailsAfterApplying);
        rs.SessionStateProxy.SetVariable("SendAsInherited", SendAsInherited);
        rs.SessionStateProxy.SetVariable("SendAsBelowOnly", OnPremSendAsBelowOnly);
        rs.SessionStateProxy.SetVariable("SendAsOfUnreportedInheritance", OnPremSendAsOfUnreportedInheritance);
        rs.SessionStateProxy.SetVariable("StaleReads", StaleReads);
        rs.SessionStateProxy.SetVariable("StaleReadsShow", StaleReadsShow);
        rs.SessionStateProxy.SetVariable("OnPremAccounts", OnPremAccounts);
        rs.SessionStateProxy.SetVariable("OnPremMailboxes", OnPremMailboxes);
        rs.SessionStateProxy.SetVariable("RemoteMailboxes", RemoteMailboxes);
        rs.SessionStateProxy.SetVariable("OnPremMailTipKnobs", OnPremMailTipKnobs);
        rs.SessionStateProxy.SetVariable("OnPremTransportFailures", OnPremTransportFailures);
        rs.SessionStateProxy.SetVariable("FailuresAfterSetPlace", FailuresAfterSetPlace);
        rs.SessionStateProxy.SetVariable("ListMembers", ListMembers);
        rs.SessionStateProxy.SetVariable("ReadAnswers", ReadAnswers);
        rs.SessionStateProxy.SetVariable("ListSyncState", ListSyncState);
        rs.SessionStateProxy.SetVariable("DefaultListAddress", DefaultListAddress);
        rs.SessionStateProxy.SetVariable("ListAddresses", ListAddresses);
        rs.SessionStateProxy.SetVariable("DefaultListGuid", DefaultListGuid);
        rs.SessionStateProxy.SetVariable("ListGuids", ListGuids);
        rs.SessionStateProxy.SetVariable("MissingLists", MissingLists);
        rs.SessionStateProxy.SetVariable("MissingListsInBareText", MissingListsInBareText);
        rs.SessionStateProxy.SetVariable("AmbiguousLists", AmbiguousLists);
        rs.SessionStateProxy.SetVariable("ListsAnsweringTwice", ListsAnsweringTwice);
        rs.SessionStateProxy.SetVariable("CreatedListGuid", CreatedListGuid);
        rs.SessionStateProxy.SetVariable("DirectoryGroupMailInItsDomain", DirectoryGroupMailInItsDomain);
        rs.SessionStateProxy.SetVariable("ListNamesakes", ListNamesakes);
        rs.SessionStateProxy.SetVariable("DirectoryGroupAttributes", DirectoryGroupAttributes);
        rs.SessionStateProxy.SetVariable("DirectoryGroupGuids", DirectoryGroupGuids);
        rs.SessionStateProxy.SetVariable("DirectoryGroupMembers", DirectoryGroupMembers);
        rs.SessionStateProxy.SetVariable("DirectoryGroupReadBack", DirectoryGroupReadBack);
        rs.SessionStateProxy.SetVariable("DirectoryGroupMemberReadBack", DirectoryGroupMemberReadBack);
        rs.SessionStateProxy.SetVariable("DirectoryGroupDnFormat", DirectoryGroupDnFormat);
        rs.SessionStateProxy.SetVariable("DirectoryDomainDn", DirectoryDomainDn);
        rs.SessionStateProxy.SetVariable("DirectoryDomains", DirectoryDomains);
        rs.SessionStateProxy.SetVariable("DirectoryGroupDomains", DirectoryGroupDomains);
        rs.SessionStateProxy.SetVariable("GlobalCatalogs", GlobalCatalogs);
        rs.SessionStateProxy.SetVariable("AdwsMaxGroupOrMemberEntries", AdwsMaxGroupOrMemberEntries);
        rs.SessionStateProxy.SetVariable("DuplicateMemberValueError", DuplicateMemberValueError);
        rs.SessionStateProxy.SetVariable("DuplicateMemberValueRefusal", DuplicateMemberValueRefusal);
        rs.SessionStateProxy.SetVariable("SetAdGroupFailsAfterApplying", SetAdGroupFailsAfterApplying);
        rs.SessionStateProxy.SetVariable("MemberReadBackFailure", MemberReadBackFailure);
        rs.SessionStateProxy.SetVariable("SetAdGroupReportsErrorWithoutThrowing", SetAdGroupReportsErrorWithoutThrowing);
        rs.SessionStateProxy.SetVariable("SetAdGroupChangesNothing", SetAdGroupChangesNothing);
        rs.SessionStateProxy.SetVariable("SetAdUserChangesNothing", SetAdUserChangesNothing);
        rs.SessionStateProxy.SetVariable("SetAdUserReportsErrorWithoutThrowing", SetAdUserReportsErrorWithoutThrowing);
        rs.SessionStateProxy.SetVariable("AttributeReadBackFailure", AttributeReadBackFailure);
        rs.SessionStateProxy.SetVariable("AttributeReadBackAnswersAs", AttributeReadBackAnswersAs);
        rs.SessionStateProxy.SetVariable("DirectoryServerFailures", DirectoryServerFailures);
        rs.SessionStateProxy.SetVariable("DomainControllers", DomainControllers);
        rs.SessionStateProxy.SetVariable("RediscoveredDomainControllers", RediscoveredDomainControllers);
        rs.SessionStateProxy.SetVariable("ReadOnlyDomainControllers", ReadOnlyDomainControllers);
        rs.SessionStateProxy.SetVariable("DomainControllerHostNameAsString", DomainControllerHostNameAsString);
        rs.SessionStateProxy.SetVariable("DomainNameReadsLag", DomainNameReadsLag);
        rs.SessionStateProxy.SetVariable("BeforeLastWrite", new Hashtable(StringComparer.OrdinalIgnoreCase));
        rs.SessionStateProxy.SetVariable("SetAdUserFailsAfterApplying", SetAdUserFailsAfterApplying);
        rs.SessionStateProxy.SetVariable("ImportModuleFailureAfterSetPlace", ImportModuleFailureAfterSetPlace);
        rs.SessionStateProxy.SetVariable("ObjectReadFailureAfterSetPlace", ObjectReadFailureAfterSetPlace);
        rs.SessionStateProxy.SetVariable("ObjectDnAfterSetPlace", ObjectDnAfterSetPlace);
        rs.SessionStateProxy.SetVariable("ImportModuleFailure", ImportModuleFailure);
        rs.SessionStateProxy.SetVariable("ImportModuleReportsErrorWithoutThrowing", ImportModuleReportsErrorWithoutThrowing);
        rs.SessionStateProxy.SetVariable("ObjectReadAnswersAs", ObjectReadAnswersAs);
        rs.SessionStateProxy.SetVariable("ObjectReadAnswersAsAfterSetPlace", ObjectReadAnswersAsAfterSetPlace);
        rs.SessionStateProxy.SetVariable("AnotherAddLandsFirst", AnotherAddLandsFirst);
        using var init = PowerShell.Create();
        init.Runspace = rs;
        init.AddScript(definitions);
        init.Invoke();
        if (init.HadErrors)
            throw new InvalidOperationException("stand-in definitions failed: "
                + string.Join(" | ", init.Streams.Error.Select(e => e.ToString())));
    }

    // Recording helper plus one stand-in per cmdlet the four modules call. Advanced functions, so
    // a parameter the code passes and the stand-in does not declare is a binding error - a
    // stand-in cannot silently swallow an argument the real cmdlet would have received.
    private const string StandIns = """
        function global:Write-StandInCall([string] $Command, $Bound) {
            $row = @{ '__Command' = $Command }
            foreach ($key in $Bound.Keys) { if ($key -ne 'ErrorAction') { $row[$key] = $Bound[$key] } }
            [void]$global:Calls.Add($row)
            $failure = $global:Failures[$Command]
            if ($failure) { throw $failure }
            # A refusal is a non-terminating error: the calling stand-in's -ErrorAction, which this scope inherits, decides
            # whether it is thrown (Stop), recorded (none) or suppressed without a trace (SilentlyContinue).
            $refusal = $global:Refusals[$Command]
            if ($refusal) { Write-Error "$refusal" -ErrorId $global:AnsweredErrorId -Category InvalidArgument }
            $warning = $global:Warnings[$Command]
            if ($warning) { Write-Warning $warning }
        }
        # Not found is a non-terminating error, as on the real cmdlets: -ErrorAction Stop makes it
        # throw, -ErrorAction Ignore swallows it.
        function global:Find-StandInMailbox($Identity) {
            $entry = $global:Mailboxes["$Identity"]
            # A mailbox that lives on-premises is held by the on-premises session alone.
            if ($null -eq $entry -and $global:OnPremSide) { $entry = $global:OnPremMailboxes["$Identity"] }
            if ($null -eq $entry) { Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'." }
            $entry
        }
        # One recipient as a read answers it. In the on-premises session, for a recipient whose mail tip was written
        # there (Set-StandInMailTip): OnPremMailTipKnobs' ReadBackFailure fails the read, and ReadBacksBehind answers
        # that many reads with the tip as it was before the write. AnswersAs answers another recipient's Guid, and
        # AnswersTwice answers twice, for any on-premises read.
        function global:Write-StandInRecipient([string] $Identity, $Entry, [bool] $Pinned = $false) {
            $onPrem = [bool]$global:OnPremSide
            $written = $onPrem -and [bool]$global:OnPremMailTipKnobs["Written|$Identity"]
            if ($written -and $global:OnPremMailTipKnobs['ReadBackFailure']) { Write-Error "$($global:OnPremMailTipKnobs['ReadBackFailure'])"; return }
            $answer = $Entry.Clone()
            $behind = $global:OnPremMailTipKnobs['ReadBacksBehind']
            if ($written -and $behind -gt 0) {
                $global:OnPremMailTipKnobs['ReadBacksBehind'] = $behind - 1
                $answer['MailTip'] = $global:OnPremMailTipKnobs["Before|$Identity"]
            }
            # ReadBackOmitsMailTip: a read after the write answers the recipient without its mail tip property.
            if ($written -and $global:OnPremMailTipKnobs['ReadBackOmitsMailTip']) { $answer.Remove('MailTip') }
            # UnpinnedReadsLag: a read that names no domain controller is answered by one the write has not reached.
            if ($written -and $global:OnPremMailTipKnobs['UnpinnedReadsLag'] -and -not $Pinned) { $answer['MailTip'] = $global:OnPremMailTipKnobs["Before|$Identity"] }
            if ($onPrem -and $global:OnPremMailTipKnobs['AnswersAs']) { $answer['Guid'] = [guid]"$($global:OnPremMailTipKnobs['AnswersAs'])" }
            New-Object psobject -Property $answer
            if ($onPrem -and $global:OnPremMailTipKnobs['AnswersTwice']) { New-Object psobject -Property $answer }
        }
        # A mail tip write on a recipient's entry, so a read sees what it did: the tip as sent - none for a clear - unless
        # LostWrites names the command, a write accepted that changed nothing; FailsAfterApplying then throws its message,
        # a write that was applied and whose call still failed.
        function global:Set-StandInMailTip([string] $Command, [string] $Identity, $Entry, $Bound) {
            if (-not $Bound.ContainsKey('MailTip')) { return }
            $global:OnPremMailTipKnobs["Before|$Identity"] = $Entry['MailTip']
            $global:OnPremMailTipKnobs["Written|$Identity"] = $true
            if (-not $global:LostWrites[$Command]) {
                $tip = $Bound['MailTip']
                # As Exchange keeps a mail tip, when a test says so: the text inside html and body tags.
                if ($null -ne $tip -and $global:OnPremSide -and $global:OnPremMailTipKnobs['KeepsHtml']) { $tip = "<html>`n<body>`n$tip`n</body>`n</html>" }
                $Entry['MailTip'] = $tip
            }
            if ($global:FailsAfterApplying[$Command]) { throw $global:FailsAfterApplying[$Command] }
        }
        # -DomainController is a parameter of on-premises Exchange alone: Exchange Online's cmdlets have none.
        function global:Test-StandInDomainController($Bound) {
            if ($Bound.ContainsKey('DomainController') -and -not $global:OnPremSide) { Write-Error "A parameter cannot be found that matches parameter name 'DomainController'."; return $false }
            $true
        }
        # Whether on-premises Exchange finds a recipient where it was asked: NeedsDomainController names the one
        # controller through which it does - a recipient in a domain the session's own scope does not search.
        function global:Test-StandInRecipientScope($Bound) {
            $needs = $global:OnPremMailTipKnobs['NeedsDomainController']
            (-not $needs) -or ("$($Bound['DomainController'])" -eq "$needs")
        }
        function global:Get-Mailbox {
            [CmdletBinding()] param([Parameter(Position = 0)] $Identity, $DomainController)
            Write-StandInCall 'Get-Mailbox' $PSBoundParameters
            if (-not (Test-StandInDomainController $PSBoundParameters)) { return }
            $entry = Find-StandInMailbox $Identity
            if ($null -ne $entry) { Write-StandInRecipient "$Identity" $entry $PSBoundParameters.ContainsKey('DomainController') }
        }
        function global:Get-Recipient {
            [CmdletBinding()] param([Parameter(Position = 0)] $Identity)
            Write-StandInCall 'Get-Recipient' $PSBoundParameters
            $entry = $global:Mailboxes["$Identity"]
            if ($null -ne $entry) { foreach ($one in @($entry)) { New-Object psobject -Property $one }; return } # several, for a name they share
            # A GUID names one object or none: one the stand-in does not hold is not found, as Exchange answers it. Any
            # other string is a recipient the test did not describe, answered under the address asked.
            $asGuid = [guid]::Empty
            if ([guid]::TryParse("$Identity", [ref] $asGuid)) {
                Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'."
                return
            }
            # Its Guid is made from the address asked, so a write that names the recipient by Exchange's GUID for it
            # names one the test can tell (ExchangeWriteHarness.UndescribedRecipient).
            $hash = [System.Security.Cryptography.MD5]::HashData([System.Text.Encoding]::UTF8.GetBytes("$Identity".ToLowerInvariant()))
            [pscustomobject]@{ PrimarySmtpAddress = "$Identity"; Guid = [guid]::new($hash) }
        }
        function global:Add-MailboxPermission {
            [CmdletBinding()] param($Identity, $User, $AccessRights, $AutoMapping, $Confirm)
            Write-StandInCall 'Add-MailboxPermission' $PSBoundParameters
        }
        function global:Remove-MailboxPermission {
            [CmdletBinding()] param($Identity, $User, $AccessRights, $Confirm)
            Write-StandInCall 'Remove-MailboxPermission' $PSBoundParameters
        }
        # Whether a read shows a Send As entry: from the entries, unless the read is one of the stale ones a test set.
        function global:Test-StandInSendAsShown([string] $Command, [string] $Key) {
            $stale = $global:StaleReads[$Command]
            if ($stale -gt 0) { $global:StaleReads[$Command] = $stale - 1; return [bool]$global:StaleReadsShow[$Command] }
            [bool]$global:SendAsEntries[$Key]
        }
        function global:Add-RecipientPermission {
            [CmdletBinding()] param($Identity, $Trustee, $AccessRights, $Confirm)
            Write-StandInCall 'Add-RecipientPermission' $PSBoundParameters
            if (-not $global:LostWrites['Add-RecipientPermission']) { $global:SendAsEntries["EXO|$Identity|$Trustee"] = $true }
            if ($global:FailsAfterApplying['Add-RecipientPermission']) { throw $global:FailsAfterApplying['Add-RecipientPermission'] }
        }
        function global:Remove-RecipientPermission {
            [CmdletBinding()] param($Identity, $Trustee, $AccessRights, $Confirm)
            Write-StandInCall 'Remove-RecipientPermission' $PSBoundParameters
            if (-not $global:LostWrites['Remove-RecipientPermission']) { $global:SendAsEntries.Remove("EXO|$Identity|$Trustee") }
            if ($global:FailsAfterApplying['Remove-RecipientPermission']) { throw $global:FailsAfterApplying['Remove-RecipientPermission'] }
        }
        function global:Get-RecipientPermission {
            [CmdletBinding()] param($Identity, $Trustee, $AccessRights)
            Write-StandInCall 'Get-RecipientPermission' $PSBoundParameters
            if ($PSBoundParameters.ContainsKey('Trustee')) { Write-StandInRecipientPermission $Identity $Trustee; return }
            # With no -Trustee, the mailbox's entries: each trustee any of them is kept for, as asked one by one.
            $prefix = "EXO|$Identity|"
            $trustees = @($global:SendAsEntries.Keys) + @($global:SendAsDenies.Keys) + @($global:SendAsInherited.Keys) |
                Where-Object { "$_".StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) } |
                ForEach-Object { "$_".Substring($prefix.Length) } | Select-Object -Unique
            foreach ($one in $trustees) { Write-StandInRecipientPermission $Identity $one }
        }
        function global:Write-StandInRecipientPermission($Identity, $Trustee) {
            if (Test-StandInSendAsShown 'Get-RecipientPermission' "EXO|$Identity|$Trustee") {
                [pscustomobject]@{ Identity = "$Identity"; Trustee = "$Trustee"; AccessControlType = 'Allow'; AccessRights = @('SendAs'); IsInherited = $false }
            }
            if ($global:SendAsDenies["EXO|$Identity|$Trustee"]) {
                [pscustomobject]@{ Identity = "$Identity"; Trustee = "$Trustee"; AccessControlType = 'Deny'; AccessRights = @('SendAs'); IsInherited = ("$($global:SendAsDenies["EXO|$Identity|$Trustee"])" -eq 'inherited') }
            }
            if ($global:SendAsInherited["EXO|$Identity|$Trustee"]) {
                [pscustomobject]@{ Identity = "$Identity"; Trustee = "$Trustee"; AccessControlType = 'Allow'; AccessRights = @('SendAs'); IsInherited = $true }
            }
        }
        function global:Get-MailboxFolderStatistics {
            [CmdletBinding()] param($Identity, $FolderScope)
            Write-StandInCall 'Get-MailboxFolderStatistics' $PSBoundParameters
            $entry = Find-StandInMailbox $Identity
            if ($null -ne $entry) { [pscustomobject]@{ FolderPath = '\' + $entry.CalendarFolder; FolderType = 'Calendar'; Name = $entry.CalendarFolder } }
        }
        # A folder permission command refused for one user (FolderPermissionRefusals, '<command>|<user>'): a
        # non-terminating error carrying the id of an error Exchange answers with and a refusal's category, as Refusals
        # is for the whole command - or, for a value that is not text, that failure thrown as it is. Answers whether
        # the command was refused: a refused command changes nothing of the folder.
        function global:Write-StandInFolderPermissionRefusal([string] $Command, $User) {
            $refusal = $global:FolderPermissionRefusals["$Command|$User"]
            if (-not $refusal) { return $false }
            if ($refusal -isnot [string]) { throw $refusal }
            Write-Error "$refusal" -ErrorId $global:AnsweredErrorId -Category InvalidArgument
            $true
        }
        # One calendar folder, kept as Exchange keeps one, under the identity the commands name it by
        # (FolderPermissionFolders): the users who hold an entry on it, in the order they were given one, and the rights
        # each holds. A folder is first seen holding what FolderPermissionUsers lists, less FolderPermissionsWithNoEntry,
        # at the rights FolderPermissionRights gives. Names are compared as PowerShell compares text, whatever their case.
        function global:Get-StandInFolder($Identity) {
            $folder = $global:FolderPermissionFolders["$Identity"]
            if ($null -eq $folder) {
                $users = [System.Collections.ArrayList]::new()
                foreach ($user in @($global:FolderPermissionUsers)) {
                    if (-not ($global:FolderPermissionsWithNoEntry -contains "$user")) { [void]$users.Add("$user") }
                }
                $rights = @{}
                foreach ($key in @($global:FolderPermissionRights.Keys)) { $rights["$key"] = "$($global:FolderPermissionRights[$key])" }
                $folder = @{ Users = $users; Rights = $rights }
                $global:FolderPermissionFolders["$Identity"] = $folder
            }
            $folder
        }
        function global:Test-StandInFolderEntry($Folder, $User) { $Folder.Users -contains "$User" }
        function global:Remove-StandInListed($List, $User) {
            for ($i = $List.Count - 1; $i -ge 0; $i--) { if ("$($List[$i])" -eq "$User") { $List.RemoveAt($i) } }
        }
        # Exchange's answer about an entry that is not there, or is there already, in the one shape recorded from
        # production - the module's record, rethrown, nothing in it but its words naming what Exchange refused. It
        # quotes the user by the name FolderPermissionDisplayNames gives, or as the command sent it.
        function global:Stop-StandInFolderPermission([string] $Sentence, $User) {
            $named = $global:FolderPermissionDisplayNames["$User"]
            if (-not $named) { $named = "$User" }
            throw $global:NewRecordedRefusal.Invoke("$Sentence $named.")
        }
        function global:Get-StandInFolderRights($Folder, $User) {
            $rights = $Folder.Rights["$User"]
            if ($null -eq $rights) { 'None' } else { "$rights" }
        }
        function global:Get-MailboxFolderPermission {
            [CmdletBinding()] param($Identity, $User)
            Write-StandInCall 'Get-MailboxFolderPermission' $PSBoundParameters
            $folder = Get-StandInFolder $Identity
            # With -User, that user's one entry - the rights the last Set or Add that was applied left, None when no
            # write set them - or Exchange's answer that the user holds none. Without it, every entry the folder holds.
            if ($PSBoundParameters.ContainsKey('User')) {
                if (Write-StandInFolderPermissionRefusal 'Get-MailboxFolderPermission' $User) { return }
                if (-not (Test-StandInFolderEntry $folder $User)) { Stop-StandInFolderPermission 'There is no existing permission entry found for user:' $User }
                if ($global:FolderPermissionReadBackRow.Count -gt 0) { $global:FolderPermissionReadBackRow[0]; return }
                [pscustomobject]@{ User = "$User"; AccessRights = @(Get-StandInFolderRights $folder $User) }
                return
            }
            foreach ($holder in @($folder.Users)) { [pscustomobject]@{ User = "$holder"; AccessRights = @(Get-StandInFolderRights $folder $holder) } }
        }
        # A folder permission write as the stand-in applies it: the rights are kept for a read-back unless LostWrites
        # names the command, and FailsAfterApplying then fails the call whose write was applied.
        function global:Set-StandInFolderPermission([string] $Command, $Folder, $User, $AccessRights) {
            if (-not $global:LostWrites[$Command]) { $Folder.Rights["$User"] = "$AccessRights" }
            if ($global:FailsAfterApplying[$Command]) { throw $global:FailsAfterApplying[$Command] }
        }
        # A Set changes the entry a user holds, and is answered that there is none for a user who holds none; an Add
        # gives a user an entry, and is answered that one exists for a user who holds one; a Remove takes an entry away,
        # and is answered that there is none for a user who holds none.
        function global:Set-MailboxFolderPermission {
            [CmdletBinding()] param($Identity, $User, $AccessRights)
            Write-StandInCall 'Set-MailboxFolderPermission' $PSBoundParameters
            if (Write-StandInFolderPermissionRefusal 'Set-MailboxFolderPermission' $User) { return }
            $folder = Get-StandInFolder $Identity
            if (-not (Test-StandInFolderEntry $folder $User)) { Stop-StandInFolderPermission 'There is no existing permission entry found for user:' $User }
            Set-StandInFolderPermission 'Set-MailboxFolderPermission' $folder $User $AccessRights
        }
        function global:Add-MailboxFolderPermission {
            [CmdletBinding()] param($Identity, $User, $AccessRights)
            Write-StandInCall 'Add-MailboxFolderPermission' $PSBoundParameters
            if (Write-StandInFolderPermissionRefusal 'Add-MailboxFolderPermission' $User) { return }
            $folder = Get-StandInFolder $Identity
            if (Test-StandInFolderEntry $folder $User) { Stop-StandInFolderPermission 'An existing permission entry was found for user:' $User }
            if (-not $global:LostWrites['Add-MailboxFolderPermission']) { [void]$folder.Users.Add("$User") }
            Set-StandInFolderPermission 'Add-MailboxFolderPermission' $folder $User $AccessRights
        }
        function global:Remove-MailboxFolderPermission {
            [CmdletBinding()] param($Identity, $User, $Confirm)
            Write-StandInCall 'Remove-MailboxFolderPermission' $PSBoundParameters
            if (Write-StandInFolderPermissionRefusal 'Remove-MailboxFolderPermission' $User) { return }
            $folder = Get-StandInFolder $Identity
            if (-not (Test-StandInFolderEntry $folder $User)) { Stop-StandInFolderPermission 'There is no existing permission entry found for user:' $User }
            if (-not $global:LostWrites['Remove-MailboxFolderPermission']) {
                Remove-StandInListed $folder.Users $User
                $folder.Rights.Remove("$User")
            }
            if ($global:FailsAfterApplying['Remove-MailboxFolderPermission']) { throw $global:FailsAfterApplying['Remove-MailboxFolderPermission'] }
            if ($global:Flagged['Remove-MailboxFolderPermission']) { $null = Get-Item 'C:\stand-in-not-here-flagged' -ErrorAction SilentlyContinue }
        }
        function global:Get-MailboxAutoReplyConfiguration {
            [CmdletBinding()] param($Identity)
            Write-StandInCall 'Get-MailboxAutoReplyConfiguration' $PSBoundParameters
            if ($null -ne (Find-StandInMailbox $Identity)) {
                $held = $global:AutoReplies[(Get-StandInAutoReplyKey $Identity)]
                if ($null -ne $held) { New-Object psobject -Property $held }
                else { [pscustomobject]@{ AutoReplyState = 'Disabled'; InternalMessage = $null; ExternalMessage = $null; StartTime = $null; EndTime = $null; ExternalAudience = 'All' } }
            }
        }
        # A read after the write shows what it sent, each message inside the HTML document Exchange keeps it as, and
        # keeps what it did not send. A lost write is accepted and changes nothing a read sees.
        function global:Set-MailboxAutoReplyConfiguration {
            [CmdletBinding()] param($Identity, $AutoReplyState, $InternalMessage, $ExternalMessage, $StartTime, $EndTime)
            Write-StandInCall 'Set-MailboxAutoReplyConfiguration' $PSBoundParameters
            if ($null -eq (Find-StandInMailbox $Identity)) { return }
            if ($global:LostWrites['Set-MailboxAutoReplyConfiguration']) { return }
            $held = @{ AutoReplyState = 'Disabled'; InternalMessage = $null; ExternalMessage = $null; StartTime = $null; EndTime = $null; ExternalAudience = 'All' }
            $key = Get-StandInAutoReplyKey $Identity
            $before = $global:AutoReplies[$key]
            if ($null -ne $before) { foreach ($setting in @($before.Keys)) { $held[$setting] = $before[$setting] } }
            $held['AutoReplyState'] = "$AutoReplyState"
            foreach ($message in 'InternalMessage', 'ExternalMessage') {
                if ($PSBoundParameters.ContainsKey($message)) { $held[$message] = "<html>`n<body>`n$($PSBoundParameters[$message])`n</body>`n</html>" }
            }
            foreach ($time in 'StartTime', 'EndTime') {
                if ($PSBoundParameters.ContainsKey($time)) { $held[$time] = $PSBoundParameters[$time] }
            }
            $global:AutoReplies[$key] = $held
        }
        # One auto-reply per mailbox, whichever of its identities names it: its GUID when the stand-in holds the mailbox.
        function global:Get-StandInAutoReplyKey($Identity) {
            $entry = $global:Mailboxes["$Identity"]
            if ($null -eq $entry -and $global:OnPremSide) { $entry = $global:OnPremMailboxes["$Identity"] }
            if ($null -ne $entry -and $null -ne $entry['ExchangeGuid']) { "$($entry['ExchangeGuid'])" } else { "$Identity" }
        }
        function global:Get-Place {
            [CmdletBinding()] param($Identity)
            Write-StandInCall 'Get-Place' $PSBoundParameters
            if ($null -ne (Find-StandInMailbox $Identity)) {
                $place = @{ City = ''; Building = ''; Capacity = 0; Floor = ''; FloorLabel = ''; DisplayDeviceName = ''; VideoDeviceName = ''; CountryOrRegion = ''; State = '' }
                $answer = $global:ReadAnswers['Get-Place']
                if ($answer) { foreach ($key in $answer.Keys) { if ($key -ne '__Omitted') { $place[$key] = $answer[$key] } } }
                if ($answer -and $answer.ContainsKey('__Omitted')) { foreach ($name in @($answer['__Omitted'])) { $place.Remove("$name") } }
                [pscustomobject]$place
            }
        }
        function global:Set-Place {
            [CmdletBinding()] param($Identity, $Building, $Capacity, $Floor, $FloorLabel, $DisplayDeviceName, $VideoDeviceName)
            Write-StandInCall 'Set-Place' $PSBoundParameters
        }
        function global:Get-MailboxRegionalConfiguration {
            [CmdletBinding()] param($Identity)
            Write-StandInCall 'Get-MailboxRegionalConfiguration' $PSBoundParameters
            if ($null -ne (Find-StandInMailbox $Identity)) {
                $regional = @{ TimeZone = '' }
                $answer = $global:ReadAnswers['Get-MailboxRegionalConfiguration']
                if ($answer) { foreach ($key in $answer.Keys) { $regional[$key] = $answer[$key] } }
                [pscustomobject]$regional
            }
        }
        function global:Set-MailboxRegionalConfiguration {
            [CmdletBinding()] param($Identity, $TimeZone)
            Write-StandInCall 'Set-MailboxRegionalConfiguration' $PSBoundParameters
        }
        function global:Set-MailboxCalendarConfiguration {
            [CmdletBinding()] param($Identity, $WorkingHoursTimeZone, $WorkDays)
            Write-StandInCall 'Set-MailboxCalendarConfiguration' $PSBoundParameters
        }
        function global:Set-CalendarProcessing {
            [CmdletBinding()] param($Identity, $AllowConflicts, $AutomateProcessing, $DeleteSubject, $AddOrganizerToSubject,
                $DeleteNonCalendarItems, $DeleteAttachments, $AllowRecurringMeetings, $MaximumDurationInMinutes,
                $EnforceSchedulingHorizon, $DeleteComments, $AllBookInPolicy, $AddAdditionalResponse, $AdditionalResponse,
                $BookingWindowInDays, $ProcessExternalMeetingMessages, $BookInPolicy, $ResourceDelegates)
            Write-StandInCall 'Set-CalendarProcessing' $PSBoundParameters
        }
        # A mail tip it is sent is written on the mailbox's entry (Set-StandInMailTip): the Exchange Online mailbox, or -
        # in the on-premises session - the mailbox that lives on-premises, which alone it finds there.
        function global:Set-Mailbox {
            [CmdletBinding()] param($Identity, $CustomAttribute9, $MailTip, $DomainController)
            Write-StandInCall 'Set-Mailbox' $PSBoundParameters
            if (-not (Test-StandInDomainController $PSBoundParameters)) { return }
            if ($global:Flagged['Set-Mailbox']) { $null = Get-Item 'C:\stand-in-not-here-flagged' -ErrorAction SilentlyContinue }
            $entry = if ($global:OnPremSide) { $global:OnPremMailboxes["$Identity"] } else { $global:Mailboxes["$Identity"] }
            if ($global:OnPremSide -and $entry -isnot [hashtable]) { Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'."; return }
            if ($entry -is [hashtable]) { Set-StandInMailTip 'Set-Mailbox' "$Identity" $entry $PSBoundParameters }
        }
        # A list's IsDirSynced (ListSyncState, aud-a2f) and PrimarySmtpAddress (ListAddresses, aud-a2k): False
        # and DefaultListAddress unless a test says otherwise; a null in either leaves the property out.
        # aud-a2m. And its Guid (ListGuids): DefaultListGuid unless a test says otherwise, a value that is not a
        # GUID as given, a null none. A list in MissingLists is not found.
        function global:ConvertTo-StandInGuid($Value) {
            $parsed = [guid]::Empty
            if ([guid]::TryParse("$Value", [ref]$parsed)) { $parsed } else { "$Value" }
        }
        # kd-89. A nested writer, so a stand-in's catch can rethrow what it wrote, as the Exchange Online module's proxy does.
        function global:Write-StandInRecord { [CmdletBinding()] param($Record) $PSCmdlet.WriteError($Record) }
        function global:Get-DistributionGroup {
            [CmdletBinding()] param($Identity)
            Write-StandInCall 'Get-DistributionGroup' $PSBoundParameters
            # aud-a2ac. Not found is reported as Exchange reports it, with the ObjectNotFound category, because that is what
            # the service now takes for an answer; every other failure here is an error it refuses on.
            # kd-89. Or as this tenant's module throws it: the sentence as bare text, no category, written and rethrown.
            if ($global:MissingListsInBareText.ContainsKey("$Identity")) {
                $named = $global:MissingListsInBareText["$Identity"]
                $record = [System.Management.Automation.ErrorRecord]::new(
                    [System.Exception]::new("||The operation couldn't be performed because object '$named' couldn't be found on 'AB1PR01MB0001.PROD.OUTLOOK.COM'."),
                    '[Server=AB1PR01MB0001,RequestId=00000000-0000-0000-0000-000000000000]',
                    [System.Management.Automation.ErrorCategory]::NotSpecified, $null)
                try { Write-StandInRecord -Record $record } catch { throw $_ }
                return
            }
            if (@($global:MissingLists | Where-Object { "$_" -ieq "$Identity" }).Count -gt 0) {
                Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'." -Category ObjectNotFound
                return
            }
            # aud-a2ac. An identity several recipients answer to, as Exchange refuses one; and the defensive case, a name
            # answered twice.
            if (@($global:AmbiguousLists | Where-Object { "$_" -ieq "$Identity" }).Count -gt 0) {
                Write-Error "The operation couldn't be performed because '$Identity' matches multiple entries."
                return
            }
            $list = @{ Name = "$Identity"; PrimarySmtpAddress = $global:DefaultListAddress; IsDirSynced = $false; Guid = [guid]$global:DefaultListGuid }
            if ($global:ListGuids.ContainsKey("$Identity")) {
                $guid = $global:ListGuids["$Identity"]
                if ($null -eq $guid) { $list.Remove('Guid') } else { $list['Guid'] = ConvertTo-StandInGuid $guid }
            }
            if ($global:ListAddresses.ContainsKey("$Identity")) {
                $address = $global:ListAddresses["$Identity"]
                if ($null -eq $address) { $list.Remove('PrimarySmtpAddress') } else { $list['PrimarySmtpAddress'] = $address }
            }
            if ($global:ListSyncState.ContainsKey("$Identity")) {
                $state = $global:ListSyncState["$Identity"]
                if ($null -eq $state) { $list.Remove('IsDirSynced') } else { $list['IsDirSynced'] = $state }
            }
            New-Object psobject -Property $list
            # aud-a2ac. A second answer for a name in ListsAnsweringTwice.
            if (@($global:ListsAnsweringTwice | Where-Object { "$_" -ieq "$Identity" }).Count -gt 0) { New-Object psobject -Property $list }
        }
        # aud-a2m. Returns the group it made, as the real cmdlet does: CreatedListGuid its Guid, a null none.
        function global:New-DistributionGroup {
            [CmdletBinding()] param($Name, [switch] $RoomList)
            Write-StandInCall 'New-DistributionGroup' $PSBoundParameters
            $group = @{ Name = "$Name" }
            if ($null -ne $global:CreatedListGuid) { $group['Guid'] = ConvertTo-StandInGuid $global:CreatedListGuid }
            New-Object psobject -Property $group
        }
        # aud-a2m. A list name a second recipient also answers to (ListNamesakes) matches two objects, and Exchange
        # refuses such an identity. Write-Error then return, so the refusal stands under any -ErrorAction.
        function global:Test-StandInAmbiguousList($Identity) { $global:ListNamesakes.ContainsKey("$Identity") }
        # aud-a2h. Exchange Online returns at most -ResultSize members, 1000 when it is not passed. A read
        # without it is refused - an error and no members - rather than answered short, so no test can
        # see a member through a read the real cmdlet would have cut off. Write-Error then return, not
        # throw: called with -ErrorAction SilentlyContinue, as the service calls it, a throw is
        # suppressed and the function carries on.
        function global:Get-DistributionGroupMember {
            [CmdletBinding()] param($Identity, $ResultSize)
            Write-StandInCall 'Get-DistributionGroupMember' $PSBoundParameters
            if (Test-StandInAmbiguousList $Identity) { Write-Error "The operation couldn't be performed because '$Identity' matches multiple entries."; return }
            if (-not $PSBoundParameters.ContainsKey('ResultSize')) {
                Write-Error "stand-in: Get-DistributionGroupMember without -ResultSize - Exchange Online would answer with its default page only, not the whole list."
                return
            }
            $members = @($global:ListMembers)
            if ("$ResultSize" -ne 'Unlimited') { $members = @($members | Select-Object -First ([int]"$ResultSize")) }
            foreach ($member in $members) { [pscustomobject]@{ PrimarySmtpAddress = $member } }
        }
        # aud-a72. A dynamic distribution group's calculated members: ListMembers, as Get-DistributionGroupMember reports them.
        function global:Get-DynamicDistributionGroupMember {
            [CmdletBinding()] param($Identity, $ResultSize)
            Write-StandInCall 'Get-DynamicDistributionGroupMember' $PSBoundParameters
            if (-not $PSBoundParameters.ContainsKey('ResultSize')) {
                Write-Error "stand-in: Get-DynamicDistributionGroupMember without -ResultSize - Exchange Online would answer with its default page only, not the whole membership."
                return
            }
            $members = @($global:ListMembers)
            if ("$ResultSize" -ne 'Unlimited') { $members = @($members | Select-Object -First ([int]"$ResultSize")) }
            foreach ($member in $members) { [pscustomobject]@{ PrimarySmtpAddress = $member } }
        }
        function global:Add-DistributionGroupMember {
            [CmdletBinding()] param($Identity, $Member)
            Write-StandInCall 'Add-DistributionGroupMember' $PSBoundParameters
            if (Test-StandInAmbiguousList $Identity) { Write-Error "The operation couldn't be performed because '$Identity' matches multiple entries."; return }
        }
        function global:Disconnect-ExchangeOnline { param($ConnectionId, $Confirm) }

        """;

    // The remote session, run locally: the script the service sends and the arguments it binds,
    // recorded, then executed against the stand-ins above. Send As pipes a mailbox object into
    // the ADPermission cmdlets, so those bind -Identity by property name, as the real ones do.
    private const string OnPremStandIns = """
        function global:Invoke-Command {
            [CmdletBinding()] param($Session, [scriptblock] $ScriptBlock, [object[]] $ArgumentList)
            [void]$global:Calls.Add(@{ '__Command' = 'Invoke-Command'; Session = $Session; Script = $ScriptBlock.ToString(); ArgumentList = $ArgumentList })
            # Sweep item 23. The Exchange endpoint is in no-language mode: Invoke-Command sends a script block as a command
            # only when it converts to one pipeline (ScriptBlock.GetPowerShell); anything else goes as script text, which the
            # endpoint refuses, running none of it.
            try { $null = if ($ArgumentList) { $ScriptBlock.GetPowerShell($ArgumentList) } else { $ScriptBlock.GetPowerShell() } }
            catch {
                $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
                    [System.Management.Automation.RemoteException]::new('The syntax is not supported by this runspace. This can occur if the runspace is in no-language mode.'),
                    'ScriptsNotAllowed', [System.Management.Automation.ErrorCategory]::ParserError, $null))
                return
            }
            # An error Exchange answered the remote command with comes back as remoting hands it back: a record of the far
            # end - a RemotingErrorRecord over a RemoteException, with the remote record's id, category and reason - on
            # this command's error stream. Non-terminating, so a write, whose Invoke-Command sets no -ErrorAction, does not
            # throw here; a read's sets Stop, which throws it. Any other failure of the script leaves as it did.
            try { & $ScriptBlock @ArgumentList }
            catch {
                if (-not "$($_.FullyQualifiedErrorId)".StartsWith($global:AnsweredErrorId)) { throw }
                $answer = [System.Management.Automation.ErrorRecord]::new(
                    [System.Management.Automation.RemoteException]::new($_.Exception.Message),
                    $_.FullyQualifiedErrorId, $_.CategoryInfo.Category, $_.TargetObject)
                $answer.CategoryInfo.Reason = $_.CategoryInfo.Reason
                $PSCmdlet.WriteError([System.Management.Automation.Runspaces.RemotingErrorRecord]::new(
                    $answer, [System.Management.Automation.Remoting.OriginInfo]::new('stand-in', [guid]::Empty)))
                return
            }
            # aud-a70 (14). The session breaking once the command was sent: it ran, and its answer never came back.
            foreach ($key in @($global:OnPremTransportFailures.Keys)) {
                if ($ScriptBlock.ToString().Contains("$key")) {
                    $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
                        [System.Management.Automation.Remoting.PSRemotingTransportException]::new("$($global:OnPremTransportFailures[$key])"),
                        'JobFailure', [System.Management.Automation.ErrorCategory]::OpenError, $Session))
                }
            }
        }
        function global:Remove-PSSession { param($Session) }
        # A cloud mailbox as on-premises Exchange holds it. Not found is a non-terminating error, as on the real cmdlet.
        function global:Get-RemoteMailbox {
            [CmdletBinding()] param([Parameter(Position = 0)] $Identity, $DomainController)
            Write-StandInCall 'Get-RemoteMailbox' $PSBoundParameters
            if (-not $global:RemoteMailboxes.ContainsKey("$Identity") -or -not (Test-StandInRecipientScope $PSBoundParameters)) { Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'."; return }
            $entry = $global:RemoteMailboxes["$Identity"]
            if ($entry -is [hashtable]) { Write-StandInRecipient "$Identity" $entry $PSBoundParameters.ContainsKey('DomainController') } else { [pscustomobject]@{ Identity = "$Identity" } }
        }
        # The mail tip of a cloud mailbox, written on its on-premises remote mailbox. One on-premises Exchange does not
        # hold as a remote mailbox is not found, as on the real cmdlet.
        function global:Set-RemoteMailbox {
            [CmdletBinding()] param([Parameter(Position = 0)] $Identity, $MailTip, $DomainController)
            Write-StandInCall 'Set-RemoteMailbox' $PSBoundParameters
            $entry = $global:RemoteMailboxes["$Identity"]
            if ($entry -isnot [hashtable] -or -not (Test-StandInRecipientScope $PSBoundParameters)) { Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'."; return }
            Set-StandInMailTip 'Set-RemoteMailbox' "$Identity" $entry $PSBoundParameters
        }
        function global:Add-ADPermission {
            [CmdletBinding()] param([Parameter(ValueFromPipelineByPropertyName)] $Identity, $User, $ExtendedRights, $Confirm)
            process {
                Write-StandInCall 'Add-ADPermission' $PSBoundParameters
                if (-not $global:LostWrites['Add-ADPermission']) { $global:SendAsEntries["AD|$Identity|$User"] = $true }
            }
        }
        function global:Remove-ADPermission {
            [CmdletBinding()] param([Parameter(ValueFromPipelineByPropertyName)] $Identity, $User, $ExtendedRights, $Confirm)
            process {
                Write-StandInCall 'Remove-ADPermission' $PSBoundParameters
                if (-not $global:LostWrites['Remove-ADPermission']) { $global:SendAsEntries.Remove("AD|$Identity|$User") }
            }
        }
        # The account an on-premises write is bound to, by its objectGUID: a remote mailbox's user object, which the
        # on-premises Get-Mailbox does not return. Not found is a non-terminating error, as on the real cmdlet - Exchange's
        # own answer, in the not-found category: a write piped from it was refused, not left unknown.
        function global:Get-User {
            [CmdletBinding()] param([Parameter(Position = 0)] $Identity)
            Write-StandInCall 'Get-User' $PSBoundParameters
            $entry = $global:OnPremAccounts["$Identity"]
            if ($null -eq $entry) { Write-Error "The operation couldn't be performed because object '$Identity' couldn't be found on 'stand-in'." -ErrorId $global:AnsweredErrorId -Category ObjectNotFound; return }
            New-Object psobject -Property $entry
        }
        # As on-premises Exchange answers: the right is written 'Send As' and read back 'Send-As'.
        function global:Get-ADPermission {
            [CmdletBinding()] param([Parameter(ValueFromPipelineByPropertyName)] $Identity, $User)
            process {
                Write-StandInCall 'Get-ADPermission' $PSBoundParameters
                if (Test-StandInSendAsShown 'Get-ADPermission' "AD|$Identity|$User") {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $false; IsInherited = $false; ExtendedRights = @('Send-As') }
                }
                $deny = "$($global:SendAsDenies["AD|$Identity|$User"])"
                if ($deny -eq 'full control') {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $true; IsInherited = $false; AccessRights = @('GenericAll'); ExtendedRights = $null }
                }
                elseif ($deny -eq 'all extended rights') {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $true; IsInherited = $false; AccessRights = @('ExtendedRight'); ExtendedRights = $null }
                }
                elseif ($global:SendAsDenies["AD|$Identity|$User"]) {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $true; IsInherited = ($deny -eq 'inherited'); ExtendedRights = @('Send-As') }
                }
                if ("$($global:SendAsInherited["AD|$Identity|$User"])" -eq 'full control') {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $false; IsInherited = $true; AccessRights = @('GenericAll'); ExtendedRights = $null }
                }
                elseif ($global:SendAsInherited["AD|$Identity|$User"]) {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $false; IsInherited = $true; ExtendedRights = @('Send-As') }
                }
                if ($global:SendAsOfUnreportedInheritance["AD|$Identity|$User"]) {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $false; ExtendedRights = @('Send-As') }
                }
                if ($global:SendAsBelowOnly["AD|$Identity|$User"]) {
                    [pscustomobject]@{ Identity = "$Identity"; User = "$User"; Deny = $false; IsInherited = $false; ExtendedRights = @('Send-As'); InheritanceType = 'Descendents' }
                }
            }
        }

        """;

    // Active Directory, for the Conference Rooms City/State/Country and room-list steps.
    private const string DirectoryStandIns = """
        function global:Write-StandInCall([string] $Command, $Bound) {
            $row = @{ '__Command' = $Command }
            foreach ($key in $Bound.Keys) { if ($key -ne 'ErrorAction' -and $key -ne 'Credential') { $row[$key] = $Bound[$key] } }
            [void]$global:Calls.Add($row)
            $failure = $global:Failures[$Command]
            if ($failure) { throw $failure }
            # aud-a2s. And once a Set-Place is recorded, FailuresAfterSetPlace the same way: the room-list add's steps fail,
            # its preflight's - all made before Set-Place - do not.
            $later = $global:FailuresAfterSetPlace[$Command]
            if ($later -and (Test-StandInAfterSetPlace)) { throw $later }
        }
        # aud-a2q. Whether a Set-Place has been recorded: the knobs named "after Set-Place" fail the City/State/Country
        # write's steps and leave its preflight's - all made before Set-Place - alone. ImportModuleFailureAfterSetPlace
        # fails the import of a runspace's module after one.
        function global:Test-StandInAfterSetPlace { @($global:Calls | Where-Object { $_['__Command'] -eq 'Set-Place' }).Count -gt 0 }
        # aud-a2r. An advanced function, so the caller's -ErrorAction Stop acts on it as on the real cmdlet: it declared
        # $ErrorAction as a plain parameter, which the preference never reached. ImportModuleFailure is reported as the
        # real cmdlet reports a module it cannot load - a non-terminating error, thrown only by the caller's Stop;
        # ImportModuleReportsErrorWithoutThrowing is written past that, with its own -ErrorAction Continue, and the import
        # carries on, the module loaded.
        function global:Import-Module {
            [CmdletBinding()] param($Name)
            if ($global:ImportModuleFailureAfterSetPlace -and (Test-StandInAfterSetPlace)) { throw "$($global:ImportModuleFailureAfterSetPlace)" }
            if ($global:ImportModuleFailure) { Write-Error "$($global:ImportModuleFailure)"; return }
            if ($global:ImportModuleReportsErrorWithoutThrowing) { Write-Error "$($global:ImportModuleReportsErrorWithoutThrowing)" -ErrorAction Continue }
        }
        # aud-a2q. Why a call's -Server cannot be used, or $null: one DirectoryServerFailures names fails with its message;
        # one the stand-in forest does not have (Get-StandInReach) cannot be contacted; no -Server - the default domain -
        # is always usable.
        function global:Get-StandInServerFailure($Bound) {
            if (-not $Bound.ContainsKey('Server')) { return $null }
            $server = "$($Bound['Server'])"
            if ($global:DirectoryServerFailures.ContainsKey($server)) { return "$($global:DirectoryServerFailures[$server])" }
            if ($null -eq (Get-StandInReach $Bound)) { return "Unable to contact the server '$server'." }
            return $null
        }
        # aud-a2r. Where a directory object lives - the forest domain its DN ends with, else the default domain (no DN, or
        # one naming no domain of the forest: aud-a2q's fallback fixtures) - and whether a call's -Server reaches it, by the
        # reach a group is found by (Get-StandInReach, Test-StandInReaches, below): the default domain with no -Server or a
        # bare port, a domain by its DNS name, every domain through the catalog.
        function global:Get-StandInObjectDomain($Entry) {
            $dn = "$($Entry['DistinguishedName'])"
            foreach ($domain in @($global:DirectoryDomains)) {
                if ($dn.EndsWith(",$domain", [StringComparison]::OrdinalIgnoreCase)) { return "$domain" }
            }
            return $global:DirectoryDomainDn
        }
        function global:Test-StandInObjectReached($Bound, $Entry) {
            Test-StandInReaches (Get-StandInReach $Bound) (Get-StandInObjectDomain $Entry)
        }
        # aud-a2p. Set-ADUser applies its -Replace to the object in DirectoryObjects, so a read-back sees what it changed -
        # unless SetAdUserChangesNothing, a write that reports success and changes nothing - and, told to
        # (SetAdUserReportsErrorWithoutThrowing), then reports an error the caller's -ErrorAction Stop does not throw: its
        # own -ErrorAction Continue. An object it does not hold is refused (Write-Error then return, so it stays refused
        # under any -ErrorAction); Failures['Set-ADUser'] throws before anything is applied. A Get-ADUser asking for
        # -Properties after a Set-ADUser is the read-back: AttributeReadBackFailure fails it, AttributeReadBackAnswersAs
        # makes another object answer it. Both take -Server, which the code passes for the preflight's routed read, the
        # write and the read-back: since aud-a2q they refuse one Get-StandInServerFailure finds unusable (Write-Error then
        # return). aud-a2r: and they find an object only in a domain the call reaches (Test-StandInObjectReached), as the
        # real cmdlets do - Get-ADUser throws its not-found, Set-ADUser writes it, and refuses the catalog, which takes no
        # write - so a wrong -Server fails a test by what the directory does with it, not only by the value a test pins.
        # ObjectReadAnswersAs, or after a Set-Place ObjectReadAnswersAsAfterSetPlace, makes another object answer the
        # object read (-Identity without -Properties). aud-a2q, after a Set-Place: ObjectReadFailureAfterSetPlace fails
        # the object read and ObjectDnAfterSetPlace changes the DN a read answers; SetAdUserFailsAfterApplying throws once
        # the -Replace is applied.
        # The AD module's own answer that a domain holds no such object, as Get-ADUser -Identity throws it: its
        # ADIdentityNotFoundException under the ObjectNotFound category - what tells a confirmed absence from a read that
        # failed.
        function global:New-StandInAdNotFound([string] $Identity) {
            [System.Management.Automation.ErrorRecord]::new(
                [System.Management.Automation.ItemNotFoundException]::new("Cannot find an object with identity: '$Identity'"),
                'ActiveDirectoryCmdlet:Microsoft.ActiveDirectory.Management.ADIdentityNotFoundException,Microsoft.ActiveDirectory.Management.Commands.GetADUser',
                [System.Management.Automation.ErrorCategory]::ObjectNotFound, $Identity)
        }
        function global:Get-ADUser {
            [CmdletBinding()] param($Identity, $Filter, $Credential, $Properties, $Server)
            Write-StandInCall 'Get-ADUser' $PSBoundParameters
            $unusable = Get-StandInServerFailure $PSBoundParameters
            if ($unusable) { Write-Error $unusable; return }
            if ($PSBoundParameters.ContainsKey('Identity')) {
                $entry = $global:DirectoryObjects["$Identity"]
                if ($null -eq $entry -or -not (Test-StandInObjectReached $PSBoundParameters $entry)) { $PSCmdlet.ThrowTerminatingError((New-StandInAdNotFound "$Identity")) }
                $afterSetPlace = Test-StandInAfterSetPlace
                if (-not $PSBoundParameters.ContainsKey('Properties') -and $global:ObjectReadFailureAfterSetPlace -and $afterSetPlace) { throw "$($global:ObjectReadFailureAfterSetPlace)" }
                $readBack = $PSBoundParameters.ContainsKey('Properties') -and @($global:Calls | Where-Object { $_['__Command'] -eq 'Set-ADUser' }).Count -gt 0
                if ($readBack -and $global:AttributeReadBackFailure) { Write-Error "$($global:AttributeReadBackFailure)"; return }
                # A read-back sent to the domain's name, not to one controller, when another controller answers it: the object
                # as it was before the last write.
                if ($readBack -and $global:DomainNameReadsLag -and (Test-StandInDomainName $PSBoundParameters) -and $global:BeforeLastWrite.ContainsKey("$Identity")) { $entry = $global:BeforeLastWrite["$Identity"] }
                $answer = New-Object psobject -Property $entry
                if ($readBack -and $global:AttributeReadBackAnswersAs) { $answer.ObjectGUID = [guid]"$($global:AttributeReadBackAnswersAs)" }
                $objectAs = if ($PSBoundParameters.ContainsKey('Properties')) { $null } elseif ($global:ObjectReadAnswersAsAfterSetPlace -and $afterSetPlace) { $global:ObjectReadAnswersAsAfterSetPlace } else { $global:ObjectReadAnswersAs }
                if ($objectAs) { $answer.ObjectGUID = [guid]"$objectAs" }
                if ($global:ObjectDnAfterSetPlace -and $afterSetPlace) { $answer | Add-Member -NotePropertyName DistinguishedName -NotePropertyValue "$($global:ObjectDnAfterSetPlace)" -Force }
                $answer
            }
        }
        function global:Set-ADUser {
            [CmdletBinding()] param($Identity, $Replace, $Server, $Credential)
            Write-StandInCall 'Set-ADUser' $PSBoundParameters
            $unusable = Get-StandInServerFailure $PSBoundParameters
            if ($unusable) { Write-Error $unusable; return }
            if ((Get-StandInReach $PSBoundParameters) -eq 'forest') { Write-Error 'The server is unwilling to process the request.'; return }
            $entry = $global:DirectoryObjects["$Identity"]
            if ($null -eq $entry -or -not (Test-StandInObjectReached $PSBoundParameters $entry)) { Write-Error "Cannot find an object with identity: '$Identity'"; return }
            $global:BeforeLastWrite["$Identity"] = $entry.Clone()
            if (-not $global:SetAdUserChangesNothing -and $null -ne $Replace) { foreach ($key in @($Replace.Keys)) { $entry["$key"] = $Replace[$key] } }
            if ($global:SetAdUserReportsErrorWithoutThrowing) { Write-Error "$($global:SetAdUserReportsErrorWithoutThrowing)" -ErrorAction Continue }
            if ($null -ne $global:SetAdUserFailsAfterApplying) { throw $global:SetAdUserFailsAfterApplying }
        }
        # aud-a2j. The forest: what it reports as its global catalogs (GlobalCatalogs);
        # Failures['Get-ADForest'] fails the read.
        function global:Get-ADForest {
            [CmdletBinding()] param($Credential, $Server)
            Write-StandInCall 'Get-ADForest' $PSBoundParameters
            [pscustomobject]@{ GlobalCatalogs = [string[]]@($global:GlobalCatalogs) }
        }
        # aud-a2j. What a directory call reaches, by its -Server, as with the real cmdlets: none, the default
        # domain; a leading ':' - a bare ':3268' - the default domain as well, because the real cmdlet
        # ACCEPTS that and quietly answers from the local domain (the ADDirectorySearchService incident);
        # '<catalog>:3268', every domain of the forest; a domain's DNS name, that domain; anything else,
        # nothing ($null - the caller's "Unable to contact the server").
        function global:Get-StandInDomainName([string] $DomainDn) {
            (@($DomainDn -split ',') | ForEach-Object { $_.Trim() -replace '^DC=', '' }) -join '.'
        }
        function global:Get-StandInReach($Bound) {
            if (-not $Bound.ContainsKey('Server')) { return 'default' }
            $server = "$($Bound['Server'])"
            if ($server.StartsWith(':')) { return 'default' }
            foreach ($gc in @($global:GlobalCatalogs)) {
                if (-not [string]::IsNullOrWhiteSpace("$gc") -and $server -eq "$($gc):3268") { return 'forest' }
            }
            foreach ($domain in @($global:DirectoryDomains)) {
                if ($server -eq (Get-StandInDomainName "$domain")) { return "$domain" }
                # One controller of the domain, as the locator names it, reaches that domain.
                $controller = Get-StandInDomainController (Get-StandInDomainName "$domain")
                if ($controller -and $server -eq $controller) { return "$domain" }
                # And so does the one a forced discovery names for it.
                $again = $global:RediscoveredDomainControllers[(Get-StandInDomainName "$domain")]
                if ($again -and $server -eq "$again") { return "$domain" }
            }
            return $null
        }
        # The controller the locator names for a domain: DomainControllers' host for it, else 'dc1.<domain>'; $null when a
        # test lists the domain with no host.
        function global:Get-StandInDomainController([string] $DomainName) {
            if ($global:DomainControllers.ContainsKey($DomainName)) { return $global:DomainControllers[$DomainName] }
            return "dc1.$DomainName"
        }
        # Whether a call's -Server is a domain's DNS name - which any controller of the domain may answer - rather than
        # one controller.
        function global:Test-StandInDomainName($Bound) {
            if (-not $Bound.ContainsKey('Server')) { return $false }
            foreach ($domain in @($global:DirectoryDomains)) {
                if ("$($Bound['Server'])" -eq (Get-StandInDomainName "$domain")) { return $true }
            }
            return $false
        }
        # The DC locator: one writable controller of the domain asked for, running the AD web services. It takes no
        # credential and no -Server, as the real cmdlet's -Discover form takes none. A domain the forest does not have is
        # not found (Write-Error then return, so it stays an error under any -ErrorAction); a domain listed with no host
        # answers an object with no HostName; Failures['Get-ADDomainController'] fails the discovery. -ForceDiscover
        # answers RediscoveredDomainControllers' host for the domain when a test lists one, else the same controller
        # again. HostName is a collection holding the name, as the real discovery answers it, unless
        # DomainControllerHostNameAsString; a discovery with no host answers an empty one.
        function global:Get-ADDomainController {
            [CmdletBinding()] param([switch] $Discover, [switch] $ForceDiscover, [switch] $Writable, $Service, $DomainName)
            Write-StandInCall 'Get-ADDomainController' $PSBoundParameters
            $known = @($global:DirectoryDomains | Where-Object { (Get-StandInDomainName "$_") -eq "$DomainName" }).Count -gt 0
            if (-not $known) { Write-Error "Unable to find a domain controller for the domain '$DomainName'."; return }
            $name = if ($ForceDiscover -and $global:RediscoveredDomainControllers.ContainsKey("$DomainName")) { $global:RediscoveredDomainControllers["$DomainName"] } else { Get-StandInDomainController "$DomainName" }
            if (-not $global:DomainControllerHostNameAsString) {
                $names = [System.Collections.ArrayList]::new()
                if ($name) { [void]$names.Add("$name") }
                $name = $names
            }
            [pscustomobject]@{ HostName = $name; Domain = "$DomainName" }
        }
        # The RootDSE of the controller a call is sent to: its own name, and its capabilities - with the read-only
        # domain controller capability for a -Server in ReadOnlyDomainControllers. A -Server that cannot be used
        # (Get-StandInServerFailure) fails it, as it fails Get-ADUser; Failures['Get-ADRootDSE'] fails the read itself.
        function global:Get-ADRootDSE {
            [CmdletBinding()] param($Server, $Credential)
            Write-StandInCall 'Get-ADRootDSE' $PSBoundParameters
            $unusable = Get-StandInServerFailure $PSBoundParameters
            if ($unusable) { Write-Error $unusable; return }
            $capabilities = @('1.2.840.113556.1.4.800', '1.2.840.113556.1.4.1670')
            if ($PSBoundParameters.ContainsKey('Server') -and @($global:ReadOnlyDomainControllers | Where-Object { "$_" -ieq "$Server" }).Count -gt 0) { $capabilities += '1.2.840.113556.1.4.1920' }
            [pscustomobject]@{ dnsHostName = "$Server"; supportedCapabilities = [string[]]$capabilities }
        }
        function global:Test-StandInReaches($Reach, [string] $DomainDn) {
            if ($Reach -eq 'forest') { return $true }
            if ($Reach -eq 'default') { return $DomainDn -eq $global:DirectoryDomainDn }
            return $DomainDn -eq "$Reach"
        }
        # A group's domain (DirectoryGroupDomains, else the default one) and its DN there; and the groups a
        # reach sees.
        function global:Get-StandInGroupDomain([string] $Guid) {
            $domain = $global:DirectoryGroupDomains[$Guid]
            if ($domain) { return "$domain" }
            return $global:DirectoryDomainDn
        }
        function global:Get-StandInGroupDn([string] $Guid) { $global:DirectoryGroupDnFormat -f $Guid, (Get-StandInGroupDomain $Guid) }
        function global:Find-StandInGroups($Reach) {
            foreach ($g in @($global:DirectoryGroupGuids)) { if (Test-StandInReaches $Reach (Get-StandInGroupDomain "$g")) { "$g" } }
        }
        # A search answers with the groups its -LDAPFilter matches, not every group it reaches: the filter is
        # read as the clauses the service builds - "(<attribute>=<value>)", alone or inside "(|...)" - by
        # StandInLdapFilter, which reads a value as a directory does: \XX is that one character, a bare * is a
        # wildcard. A group matches when any clause matches its attribute (DirectoryGroupAttributes, or the
        # default mail and the CN as both names), case-insensitively as Active Directory compares these
        # attributes; an attribute the group lacks reads as empty, so "(mail=)" finds every group without
        # one - the worst a search by a blank address could do. A filter in any other shape is an error, and
        # so is a search by -Filter, so a test cannot pass through a filter the stand-in did not evaluate.
        function global:Get-StandInGroupAttribute([string] $Guid, [string] $Name) {
            $attributes = $global:DirectoryGroupAttributes[$Guid]
            if ($null -eq $attributes) {
                $cn = "Group $Guid"
                $attributes = @{ mail = $global:DefaultListAddress; displayName = $cn; name = $cn }
            }
            foreach ($key in @($attributes.Keys)) { if ("$key" -ieq $Name) { return "$($attributes[$key])" } }
            return ''
        }
        function global:Test-StandInGroupMatches($Clauses, [string] $Guid) {
            foreach ($clause in $Clauses) {
                if ((Get-StandInGroupAttribute $Guid $clause[0]) -imatch $clause[1]) { return $true }
            }
            return $false
        }
        # A search answers with every group the call reaches that its filter matches,
        # by objectGUID and DN. A read
        # by -Identity (a DN or an objectGUID) answers with that group when the call reaches it - as another
        # object when DirectoryGroupReadBack names the identity, or, for a read of the member attribute,
        # DirectoryGroupMemberReadBack - and with its member attribute when -Properties asks for it;
        # Failures['Get-ADGroup -Identity'] fails every read by identity. Its errors are Write-Error then
        # return, so they stay errors under any -ErrorAction. aud-a2s: Failures['Get-ADGroup -Properties member']
        # (MemberReadFailureKey) fails only a read of the member attribute - the membership read, which the key above
        # cannot reach, failing the group's re-read before it; and FailuresAfterSetPlace holds either key for the calls
        # made after a Set-Place.
        # The groups a catalog search with no -SearchBase answers: those of the catalog host's own domain and of the
        # domains whose names lie under it, its tree - and a group whose DN names no domain at all, which no tree
        # excludes. A catalog host in no stand-in domain answers none.
        function global:Find-StandInCatalogTreeGroups([string] $Server) {
            $name = $Server -replace ':3268$', ''
            $own = $null
            foreach ($domain in @($global:DirectoryDomains)) {
                if ($name.EndsWith('.' + (Get-StandInDomainName "$domain"), [StringComparison]::OrdinalIgnoreCase)) { $own = "$domain" }
            }
            if ($null -eq $own) { return }
            foreach ($g in @(Find-StandInGroups 'forest')) {
                $domain = "$(Get-StandInGroupDomain "$g")"
                if ($domain -ieq $own -or $domain.EndsWith(",$own", [StringComparison]::OrdinalIgnoreCase) -or $domain -notmatch 'DC=') { "$g" }
            }
        }
        function global:Get-ADGroup {
            [CmdletBinding()] param($Filter, $LDAPFilter, $Identity, $Properties, $Server, $Credential, $SearchBase)
            Write-StandInCall 'Get-ADGroup' $PSBoundParameters
            $reach = Get-StandInReach $PSBoundParameters
            if ($null -eq $reach) { Write-Error "Unable to contact the server '$Server'."; return }
            $reached = @(Find-StandInGroups $reach)
            # A search sent to the catalog with no -SearchBase starts, as the AD cmdlets do, at the catalog's own domain
            # partition: it answers the groups of that domain and of the domains under it in its tree, not another
            # tree's. Only an explicitly empty -SearchBase searches every partition of the forest.
            if ($reach -eq 'forest' -and -not $PSBoundParameters.ContainsKey('Identity') -and -not ($PSBoundParameters.ContainsKey('SearchBase') -and "$SearchBase" -eq '')) {
                $reached = @(Find-StandInCatalogTreeGroups "$Server")
            }
            if (-not $PSBoundParameters.ContainsKey('Identity')) {
                if ($PSBoundParameters.ContainsKey('Filter')) { Write-Error "stand-in: a group search by -Filter ('$Filter') is not evaluated."; return }
                $clauses = [ExchangeAdminWeb.Tests.StandInLdapFilter]::Read("$LDAPFilter")
                if ($null -eq $clauses) { Write-Error "stand-in: cannot read the filter '$LDAPFilter'."; return }
                foreach ($group in $reached) {
                    if (Test-StandInGroupMatches $clauses "$group") {
                        [pscustomobject]@{ ObjectGUID = [guid]"$group"; DistinguishedName = (Get-StandInGroupDn "$group") }
                    }
                }
                return
            }
            $failure = $global:Failures['Get-ADGroup -Identity']
            if (-not $failure -and $global:FailuresAfterSetPlace['Get-ADGroup -Identity'] -and (Test-StandInAfterSetPlace)) { $failure = $global:FailuresAfterSetPlace['Get-ADGroup -Identity'] }
            if ($failure) { Write-Error $failure; return }
            $group = @($reached | Where-Object { "$Identity" -eq (Get-StandInGroupDn "$_") -or "$Identity" -eq "$_" })
            if ($group.Count -ne 1) { Write-Error "Cannot find an object with identity: '$Identity'"; return }
            $memberRead = @($Properties) -contains 'member'
            $memberFailure = $global:Failures['Get-ADGroup -Properties member']
            if (-not $memberFailure -and $global:FailuresAfterSetPlace['Get-ADGroup -Properties member'] -and (Test-StandInAfterSetPlace)) { $memberFailure = $global:FailuresAfterSetPlace['Get-ADGroup -Properties member'] }
            if ($memberRead -and $memberFailure) { Write-Error $memberFailure; return }
            # aud-a2n. MemberReadBackFailure: a member read after any Set-ADGroup fails - the read-back, not the checks before it.
            if ($memberRead -and $global:MemberReadBackFailure -and @($global:Calls | Where-Object { $_['__Command'] -eq 'Set-ADGroup' }).Count -gt 0) { Write-Error "$($global:MemberReadBackFailure)"; return }
            $answer = $global:DirectoryGroupReadBack["$Identity"]
            if ($memberRead -and $global:DirectoryGroupMemberReadBack.ContainsKey("$Identity")) { $answer = $global:DirectoryGroupMemberReadBack["$Identity"] }
            $row = @{ ObjectGUID = [guid]"$(if ($answer) { $answer } else { $group[0] })"; DistinguishedName = (Get-StandInGroupDn "$($group[0])") }
            # aud-a2z. Its mail only when asked for (outside the real cmdlet's default set): DirectoryGroupMailInItsDomain,
            # else the mail the catalog search matches it by.
            if (@($Properties) -contains 'mail') {
                $mail = if ($global:DirectoryGroupMailInItsDomain.ContainsKey("$($group[0])")) { $global:DirectoryGroupMailInItsDomain["$($group[0])"] } else { Get-StandInGroupAttribute "$($group[0])" 'mail' }
                if ($mail) { $row['mail'] = "$mail" }
            }
            if ($memberRead) { $row['member'] = [string[]]@($global:DirectoryGroupMembers) }
            New-Object psobject -Property $row
        }
        # aud-a2j. The on-prem room-list add's write. Its group must be one the call reaches - routed to the
        # group's own domain - and a write sent to the catalog is refused, as the read-only catalog refuses it.
        # aud-a2l. And it writes: the DN goes on the member attribute (DirectoryGroupMembers, the one member list
        # the stand-in keeps for its groups), so a read-back sees it - unless SetAdGroupChangesNothing, a write
        # that reports success and changes nothing. A DN already there is refused, as Active Directory refuses
        # a value already present (DuplicateMemberValueRefusal, aud-a2n: Write-Error -Exception then return, so
        # the exception sits in the error record); AnotherAddLandsFirst puts the DN there just before the call,
        # another actor's add, and before Failures['Set-ADGroup'] can throw. aud-a2n: SetAdGroupFailsAfterApplying
        # throws after the add was applied - the write that committed and then failed. aud-a2o:
        # SetAdGroupReportsErrorWithoutThrowing, after the add, writes an error that the caller's -ErrorAction Stop
        # does not throw - its own -ErrorAction Continue - so the error stream holds a record no throw carried.
        function global:Set-ADGroup {
            [CmdletBinding()] param($Identity, $Add, $Server, $Credential)
            $member = if ($null -ne $Add) { "$($Add['member'])" } else { '' }
            if ($global:AnotherAddLandsFirst -and $member) { [void]$global:DirectoryGroupMembers.Add($member) }
            Write-StandInCall 'Set-ADGroup' $PSBoundParameters
            $reach = Get-StandInReach $PSBoundParameters
            if ($null -eq $reach) { Write-Error "Unable to contact the server '$Server'."; return }
            if ($reach -eq 'forest') { Write-Error 'The server is unwilling to process the request.'; return }
            $group = @(Find-StandInGroups $reach | Where-Object { "$Identity" -eq "$_" -or "$Identity" -eq (Get-StandInGroupDn "$_") })
            if ($group.Count -ne 1) { Write-Error "Cannot find an object with identity: '$Identity'"; return }
            if (-not $member) { return }
            if (@($global:DirectoryGroupMembers | Where-Object { "$_" -ieq $member }).Count -gt 0) { Write-Error -Exception $global:DuplicateMemberValueRefusal; return }
            if (-not $global:SetAdGroupChangesNothing) { [void]$global:DirectoryGroupMembers.Add($member) }
            if ($global:SetAdGroupReportsErrorWithoutThrowing) { Write-Error "$($global:SetAdGroupReportsErrorWithoutThrowing)" -ErrorAction Continue }
            if ($null -ne $global:SetAdGroupFailsAfterApplying) { throw $global:SetAdGroupFailsAfterApplying }
        }
        # aud-a2i. The real cmdlet resolves every member server-side: Active Directory Web Services refuses a
        # group of more than MaxGroupOrMemberEntries members (5,000 by default), and the read faults on a
        # member in another domain it cannot chase. The stand-in refuses both - Write-Error then return, so
        # it stays refused under any -ErrorAction - and otherwise answers each member's objectGUID from
        # DirectoryObjects. No production code calls it (GroupMemberListingTests pins that).
        function global:Get-ADGroupMember {
            [CmdletBinding()] param($Identity, $Server, $Credential)
            Write-StandInCall 'Get-ADGroupMember' $PSBoundParameters
            $members = @($global:DirectoryGroupMembers)
            if ($members.Count -gt $global:AdwsMaxGroupOrMemberEntries) { Write-Error 'The size limit for this request was exceeded'; return }
            if (@($members | Where-Object { -not "$_".EndsWith(",$($global:DirectoryDomainDn)", [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) {
                Write-Error 'An operations error occurred'
                return
            }
            foreach ($dn in $members) {
                $object = @($global:DirectoryObjects.Values | Where-Object { "$($_['DistinguishedName'])" -eq "$dn" })
                [pscustomobject]@{ DistinguishedName = "$dn"; ObjectGUID = $(if ($object.Count -eq 1) { $object[0]['ObjectGUID'] }) }
            }
        }
        # aud-a2j. The real cmdlet resolves its group and every -Members value on the one domain the call
        # reaches - the group's own when routed there - so a member from another domain is not found ("Cannot
        # find an object with identity ... under: ...", Group Management's live dev failure of 2026-09-03),
        # and without -Server neither is a group outside the default domain. The stand-in refuses both. No
        # production code calls it now; it is here so a restored call fails for the reason it fails live.
        function global:Add-ADGroupMember {
            [CmdletBinding()] param($Identity, $Members, $Server, $Credential)
            Write-StandInCall 'Add-ADGroupMember' $PSBoundParameters
            $reach = Get-StandInReach $PSBoundParameters
            if ($null -eq $reach) { Write-Error "Unable to contact the server '$Server'."; return }
            if ($reach -eq 'forest') { Write-Error 'The server is unwilling to process the request.'; return }
            $domain = if ($reach -eq 'default') { $global:DirectoryDomainDn } else { "$reach" }
            $group = @(Find-StandInGroups $reach | Where-Object { "$Identity" -eq "$_" -or "$Identity" -eq (Get-StandInGroupDn "$_") })
            if ($group.Count -ne 1) { Write-Error "Cannot find an object with identity: '$Identity' under: '$domain'."; return }
            foreach ($member in @($Members)) {
                $object = $global:DirectoryObjects["$member"]
                if ($null -eq $object) { $object = @($global:DirectoryObjects.Values | Where-Object { "$($_['DistinguishedName'])" -eq "$member" }) | Select-Object -First 1 }
                if ($null -eq $object -or -not "$($object['DistinguishedName'])".EndsWith(",$domain", [StringComparison]::OrdinalIgnoreCase)) {
                    Write-Error "Cannot find an object with identity: '$member' under: '$domain'."
                    return
                }
            }
        }

        """;
}

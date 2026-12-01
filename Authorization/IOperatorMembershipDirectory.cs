namespace ExchangeAdminWeb.Authorization;

/// <summary>
/// What the directory says about an account now: its transitive group SIDs (<c>tokenGroups</c>)
/// and whether it is enabled.
/// </summary>
public sealed record OperatorDirectoryMembership(IReadOnlySet<string> GroupSids, bool AccountEnabled);

/// <summary>
/// The directory reads circuit revalidation (aud-a29b) depends on.
/// </summary>
/// <remarks>
/// A seam so the decisions around it - what counts as removed, what counts as a failure - are
/// provable without a domain controller. Production is <see cref="Services.OperatorMembershipDirectory"/>,
/// over the same <see cref="ISectionAccessDirectoryCommands"/> runspace seam the section-access
/// lookup uses. The name translation sits here as well because the same check needs both: one seam,
/// one fake.
/// </remarks>
public interface IOperatorMembershipDirectory
{
    /// <summary>
    /// The current membership of the account <paramref name="userSid"/>, read from a domain
    /// controller of <paramref name="netBiosDomain"/> when given, of the host's own domain otherwise.
    /// </summary>
    /// <remarks>
    /// Never an empty answer standing in for a failure. An account with no readable group or no
    /// readable enabled state, or a lookup that did not run, throws: an empty membership would read
    /// as "removed from everything" and could not be told apart from an outage.
    /// </remarks>
    /// <exception cref="DirectoryUnavailableException">The lookup could not be performed.</exception>
    Task<OperatorDirectoryMembership> GetMembershipAsync(
        string userSid, string? netBiosDomain, CancellationToken cancellationToken);

    /// <summary>
    /// The SID <c>WindowsPrincipal.IsInRole</c> would test for a configured group NAME, or null
    /// when the name maps to no account.
    /// </summary>
    /// <remarks>
    /// <c>Security:AdminGroups</c> ships as <c>DOMAIN\Name</c>, and the policy handler authorizes it
    /// through <c>IsInRole</c>, which translates the name and tests the token for that SID. This is
    /// the same translation, so the SID compared is the one that granted access. A name that maps to
    /// nothing cannot grant through <c>IsInRole</c> either, so null is an answer, not a failure.
    /// </remarks>
    /// <exception cref="DirectoryUnavailableException">The translation could not be performed.</exception>
    string? TranslateGroupName(string groupName);
}

/// <summary>What a membership read asks a domain controller for.</summary>
public enum MembershipAskPurpose
{
    /// <summary>The forest's partitions, for the DNS name of the account's domain.</summary>
    Route,

    /// <summary>The account itself: its groups and whether it is enabled.</summary>
    Account,
}

/// <summary>How one ask of a membership read stands.</summary>
public enum MembershipAskState
{
    /// <summary>Asked, and no answer has been had yet.</summary>
    Asking,

    /// <summary>The controller answered what it was asked.</summary>
    Answered,

    /// <summary>The controller answered, and its answer is a failure: no such account, an attribute it would not give.</summary>
    AnsweredWithFailure,

    /// <summary>
    /// The ask failed in a way that is not recognised as a controller not answering, so the failure is taken as the
    /// controller's answer.
    /// </summary>
    TakenAsAnswer,

    /// <summary>The controller could not be reached, or the connection to it failed.</summary>
    DidNotAnswer,
}

/// <summary>
/// What one membership read has asked so far: each domain controller, what it was asked for, and whether it answered.
/// </summary>
/// <remarks>
/// The one account of a read, in one vocabulary, for both ways a read can end without a membership: a read that
/// fails puts it at the head of its own failure, and a read the caller gave up on - its time ran out - says nothing,
/// so the caller reads here how far it got. Written by the read and read by the caller at any moment, so every
/// member is safe to use from both.
/// <para>
/// It also carries the one thing a read can have and not return: <see cref="HeldAnswer"/>, the answer of a second
/// domain controller, kept back for as long as the controller asked first may still answer. Only the caller knows
/// when the read's time is up, so only the caller can take it.
/// </para>
/// </remarks>
public sealed class MembershipReadReport
{
    private readonly object _sync = new();
    private readonly List<Ask> _asks = [];
    private bool _begun;
    private readonly List<string> _remarks = [];
    private OperatorDirectoryMembership? _held;
    private Func<string>? _waiting;

    /// <summary>
    /// One ask. <see cref="Controller"/> is null where no controller could be named and the domain's own name was
    /// asked, which leaves the choice of controller to Windows.
    /// </summary>
    public sealed record Ask(string? Controller, MembershipAskPurpose Purpose, MembershipAskState State);

    /// <summary>Whether a directory that reports has started this read. A directory that does not report never does.</summary>
    public bool Begun
    {
        get
        {
            lock (_sync)
                return _begun;
        }
    }

    /// <summary>Every ask so far, in the order it was made.</summary>
    public IReadOnlyList<Ask> Asks
    {
        get
        {
            lock (_sync)
                return _asks.ToArray();
        }
    }

    /// <summary>Records that the read has started.</summary>
    public void Begin()
    {
        lock (_sync)
        {
            _begun = true;
            _waiting = null;
        }
    }

    /// <summary>
    /// Records that the read is with its directory and has not started: it is waiting for something, and
    /// <paramref name="why"/> says for what, in words that are right at the moment they are asked for - a caller
    /// whose time runs out during the wait reads them then. <see cref="Begin"/> ends it.
    /// </summary>
    public void Waiting(Func<string> why)
    {
        ArgumentNullException.ThrowIfNull(why);
        lock (_sync)
        {
            _begun = true;
            _waiting = why;
        }
    }

    /// <summary>
    /// Records that <paramref name="controller"/> is being asked for <paramref name="purpose"/>, and returns the ask's
    /// place for <see cref="Settle"/>.
    /// </summary>
    public int Asking(string? controller, MembershipAskPurpose purpose)
    {
        lock (_sync)
        {
            _begun = true;
            _asks.Add(new Ask(controller, purpose, MembershipAskState.Asking));
            return _asks.Count - 1;
        }
    }

    /// <summary>Records how the ask at <paramref name="ask"/> ended. The first word on an ask stands.</summary>
    public void Settle(int ask, MembershipAskState state)
    {
        lock (_sync)
        {
            if (ask >= 0 && ask < _asks.Count && _asks[ask].State == MembershipAskState.Asking)
                _asks[ask] = _asks[ask] with { State = state };
        }
    }

    /// <summary>
    /// The answer of a second domain controller, asked because the one asked first had not answered, while the read
    /// is still waiting for the first: the first asked is the one believed, so this is not the read's answer unless
    /// the first stays silent for the whole of the read's time. Null when the read holds none - and once the read
    /// has ended in any way but the caller giving it up.
    /// </summary>
    public OperatorDirectoryMembership? HeldAnswer
    {
        get
        {
            lock (_sync)
                return _held;
        }
    }

    /// <summary>Records the answer the read holds back (<see cref="HeldAnswer"/>).</summary>
    public void Hold(OperatorDirectoryMembership membership)
    {
        ArgumentNullException.ThrowIfNull(membership);
        lock (_sync)
            _held = membership;
    }

    /// <summary>The read has its result, so nothing is held back any longer.</summary>
    public void DropHeldAnswer()
    {
        lock (_sync)
            _held = null;
    }

    /// <summary>
    /// Records, as one whole sentence, something the read did that is not an ask of a domain controller: that a
    /// second one was sought, and how that ended where none could be asked.
    /// </summary>
    public void Remark(string sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence))
            return;

        lock (_sync)
            _remarks.Add(sentence.Trim());
    }

    /// <summary>
    /// The read in words: which controller was asked for what, and which answered - or, where none was asked
    /// because the read was still waiting to start, what it was waiting for; then whatever else the read recorded
    /// of itself.
    /// </summary>
    public string Describe()
    {
        Ask[] asks;
        string[] remarks;
        Func<string>? waiting;
        lock (_sync)
        {
            asks = _asks.ToArray();
            remarks = _remarks.ToArray();
            waiting = _waiting;
        }

        var asked = asks.Length > 0 ? "Asked: " + string.Join("; ", asks.Select(Said)) + "."
            : waiting is null ? "No domain controller had been asked."
            : $"No domain controller had been asked, because {waiting()}.";
        return remarks.Length == 0 ? asked : $"{asked} {string.Join(" ", remarks)}";
    }

    private static string Said(Ask ask)
    {
        var whom = ask.Controller ?? "the domain's own name, where Windows picks the domain controller,";
        var what = ask.Purpose == MembershipAskPurpose.Route ? "the route to the account's domain" : "the account";
        var how = ask.State switch
        {
            MembershipAskState.Answered => "which answered",
            MembershipAskState.AnsweredWithFailure => "which answered with a failure",
            MembershipAskState.TakenAsAnswer => "whose failure is taken as its answer",
            MembershipAskState.DidNotAnswer => "which did not answer",
            _ => "which had not answered yet",
        };

        return $"{whom} for {what}, {how}";
    }
}

/// <summary>Opt-in: a membership directory that says which domain controllers a read asked.</summary>
public interface IReportingOperatorMembershipDirectory : IOperatorMembershipDirectory
{
    /// <summary>
    /// <see cref="IOperatorMembershipDirectory.GetMembershipAsync"/>, keeping <paramref name="report"/> current
    /// while the read runs.
    /// </summary>
    /// <exception cref="DirectoryUnavailableException">The lookup could not be performed.</exception>
    Task<OperatorDirectoryMembership> GetMembershipAsync(
        string userSid, string? netBiosDomain, MembershipReadReport report, CancellationToken cancellationToken);
}

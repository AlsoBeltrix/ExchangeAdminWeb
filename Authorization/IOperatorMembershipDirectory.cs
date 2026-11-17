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

/// <summary>
/// What one membership read has asked so far: which attempt it is on, and the domain controllers it has asked.
/// </summary>
/// <remarks>
/// For the caller that stops waiting. A read that fails says in its own failure which controllers it asked; a read
/// the caller gave up on - its time ran out - says nothing, and this is where the caller reads how far it got.
/// Written by the read's worker and read by the caller at any moment, so every member is safe to use from both.
/// </remarks>
public sealed class MembershipReadReport
{
    private readonly object _sync = new();
    private readonly List<string> _asked = [];
    private int _attempts;

    /// <summary>How many attempts the read has started.</summary>
    public int Attempts
    {
        get
        {
            lock (_sync)
                return _attempts;
        }
    }

    /// <summary>The domain controllers asked so far, in the order they were first asked, each once.</summary>
    public IReadOnlyList<string> ControllersAsked
    {
        get
        {
            lock (_sync)
                return _asked.ToArray();
        }
    }

    /// <summary>Records that another attempt has started.</summary>
    public void AttemptStarted()
    {
        lock (_sync)
            _attempts++;
    }

    /// <summary>Records that <paramref name="controller"/> is being asked.</summary>
    public void Asking(string controller)
    {
        lock (_sync)
        {
            if (!_asked.Contains(controller, StringComparer.OrdinalIgnoreCase))
                _asked.Add(controller);
        }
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

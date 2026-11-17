using System.Collections;
using System.Collections.Concurrent;
using System.Security.Principal;
using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// Reads an account's current transitive group SIDs and enabled state from on-prem Active
/// Directory, for circuit revalidation (aud-a29b).
/// </summary>
/// <remarks>
/// <para>
/// Two reads of the account, through the same <see cref="ISectionAccessDirectoryCommands"/> seam and
/// PowerShell runspace the section-access lookup uses - no second directory client. First
/// <c>Get-ADUser -Identity &lt;SID&gt;</c>, asking for nothing beyond the cmdlet's defaults, for the
/// account's distinguished name. Then <c>Get-ADUser -SearchBase &lt;that name&gt; -SearchScope Base
/// -LDAPFilter (objectSid=&lt;SID&gt;) -Properties tokenGroups,Enabled</c>, from the same server.
/// </para>
/// <para>
/// Two, because <c>tokenGroups</c> is a constructed attribute Active Directory computes only in a
/// base-scope search, and an identity given as a SID is found by a subtree search: a single read by
/// SID that asks for <c>tokenGroups</c> is refused with "The requested search operation is only
/// supported for base searches" (kd-87). The second read's scope is stated in the command, not inferred from how the cmdlet
/// resolves an identity. Bound by SID, never by name: the filter makes an object at that name that
/// is not this account match nothing, which fails like any other empty answer. <c>tokenGroups</c> is
/// the directory's own transitive expansion (nesting, universal groups, the primary group), computed
/// by a domain controller of the account's domain.
/// </para>
/// <para>
/// Routing: the account's NetBIOS domain is mapped to a DNS root through the forest's
/// <c>CN=Partitions</c> crossRefs (<see cref="SectionAccessGroupDirectory.ResolveDomainServer"/>).
/// Nothing is named, defaulted or configured. A domain outside the host's forest has no crossRef and
/// fails - closed. A mapping is cached once it succeeds and forgotten after any failed read, so a
/// wrong entry costs one failed check, never a stuck one.
/// </para>
/// <para>
/// <b>One domain controller is located and asked by name; a read that fails is asked once more, at once, of a
/// different one</b> (owner ruling 2026-11-13). Every step of an attempt - the two route lookups, of a controller of
/// the host's own domain, and the two reads of the account, of a controller of the account's domain - names as
/// <c>-Server</c> a host <see cref="DomainControllerLocator"/> located for that domain just before, so a failure is
/// one controller's. The first attempt takes the locator's ordinary answer, which may come from its cache. The second
/// tells the locator to discard its cache and look again (<c>-ForceDiscover</c>): a controller that is down does not
/// answer a fresh discovery, so the one named answered just now - and the attempt refuses a locator that still names
/// the controller that failed, rather than ask it again. Only when the second attempt fails too does the read fail,
/// once. A read the second controller answers is a successful read; where two controllers would disagree because a
/// change has not replicated, the answer is the one of the read that succeeded.
/// </para>
/// <para>
/// The domain's own name - where Windows picks the controller, the only way this read was made before - is asked as
/// a last try only when no controller that was asked has failed and the locator could not name one on either
/// attempt, and is logged as a warning. That keeps the read no worse than it was where the locator itself is what
/// fails. It is never used to go round a controller that failed: Windows would pick that controller again.
/// </para>
/// <para>
/// One worker and one of <see cref="MaxConcurrentLookups"/> slots for the whole read, a fresh runspace per attempt,
/// and the caller's cancellation stops the running command and starts no further command or attempt: the
/// <see cref="AdSiteDirectory"/> shape. No attempt has a bound of its own - the caller's token bounds the read, the
/// second attempt included - so a controller that neither answers nor refuses until that bound leaves the second
/// attempt no time, and the read fails as it did before. A cancelled native worker keeps its slot until it really
/// ends, so abandoned reads cannot pile up. A cancelled read is the caller's
/// <see cref="OperationCanceledException"/>, never a directory failure, and caches nothing.
/// </para>
/// <para>
/// Strict about what counts as an answer: exactly one account from each read and no cmdlet error
/// beside it, a distinguished name from the first, an <c>Enabled</c> that reads as a bool and at
/// least one group from the second. Anything else throws, because the caller would otherwise read
/// an empty membership as "removed from everything".
/// </para>
/// <para>
/// Runs under the app pool identity, like the other read-only directory lookups (decisions
/// 2026-07-31). Where a deployment denies that identity <c>tokenGroups</c>, the attribute comes back
/// absent, the read fails and sessions end - closed and visible in the audit, never open.
/// </para>
/// </remarks>
public sealed class OperatorMembershipDirectory : IReportingOperatorMembershipDirectory
{
    internal const int MaxConcurrentLookups = 4;

    private readonly Func<ISectionAccessDirectoryCommands> _commandsFactory;
    private readonly Func<string, string?> _translateName;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _admission = new(MaxConcurrentLookups, MaxConcurrentLookups);
    private readonly ConcurrentDictionary<string, string> _domainServers = new(StringComparer.OrdinalIgnoreCase);

    public OperatorMembershipDirectory()
        : this(() => new PowerShellDirectoryCommands(), TranslateWithLsa)
    {
    }

    public OperatorMembershipDirectory(ILogger<OperatorMembershipDirectory> logger)
        : this(() => new PowerShellDirectoryCommands(), TranslateWithLsa, logger)
    {
    }

    internal OperatorMembershipDirectory(
        Func<ISectionAccessDirectoryCommands> commandsFactory,
        Func<string, string?> translateName,
        ILogger? logger = null)
    {
        _commandsFactory = commandsFactory ?? throw new ArgumentNullException(nameof(commandsFactory));
        _translateName = translateName ?? throw new ArgumentNullException(nameof(translateName));
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    internal TaskScheduler WorkerScheduler { get; init; } = TaskScheduler.Default;

    public Task<OperatorDirectoryMembership> GetMembershipAsync(
        string userSid, string? netBiosDomain, CancellationToken cancellationToken)
        => GetMembershipAsync(userSid, netBiosDomain, new MembershipReadReport(), cancellationToken);

    public async Task<OperatorDirectoryMembership> GetMembershipAsync(
        string userSid, string? netBiosDomain, MembershipReadReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (string.IsNullOrWhiteSpace(userSid))
            throw new DirectoryUnavailableException("A blank account SID reached the membership lookup.");

        await _admission.WaitAsync(cancellationToken).ConfigureAwait(false);
        var worker = Task.Factory.StartNew(() =>
        {
            try
            {
                return Read(userSid, netBiosDomain, report, cancellationToken);
            }
            finally
            {
                _admission.Release();
            }
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, WorkerScheduler);

        _ = worker.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public string? TranslateGroupName(string groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName))
            return null;

        try
        {
            return _translateName(groupName);
        }
        catch (DirectoryUnavailableException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DirectoryUnavailableException(
                $"A configured group name could not be translated to a SID: {ex.Message}", ex);
        }
    }

    internal static OperatorDirectoryMembership FromAccount(DirectoryObject account)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (account.Value("Enabled") is not bool enabled)
            throw new DirectoryUnavailableException("The account's enabled state could not be read.");

        var groups = ParseSids(account.Value("tokenGroups"));
        if (groups.Count == 0)
        {
            throw new DirectoryUnavailableException(
                "The directory returned no group memberships for the account, which no real account has.");
        }

        return new OperatorDirectoryMembership(groups, enabled);
    }

    /// <summary>
    /// The canonical SIDs in a <c>tokenGroups</c> value, whatever shape the cmdlet produced: a
    /// collection of <see cref="SecurityIdentifier"/>, binary SIDs, strings, or wrapped objects.
    /// Entries that are not canonical SIDs - an SDDL alias such as <c>BA</c> included - are dropped.
    /// </summary>
    internal static IReadOnlySet<string> ParseSids(object? value)
    {
        var sids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items(value))
        {
            var sid = AsSid(item);
            if (sid is not null)
                sids.Add(sid);
        }

        return sids;
    }

    // How an attempt finds the server it asks.
    private enum Discovery
    {
        // The locator's ordinary answer, which it may give from its cache.
        Located,

        // After a failure: the locator told to discard its cache and look again.
        Rediscovered,

        // No controller could be located at all: the domain's own name, where Windows picks the controller.
        DomainName,
    }

    // How one attempt ended. Controller is the domain controller being asked when it ended - the one that answered, or
    // the one that failed; null when none was, which for a failed attempt means the locator named none it could ask.
    private sealed record Attempt(OperatorDirectoryMembership? Membership, string? Controller, string? Reason, Exception? Error)
    {
        public string Told => Controller is null ? Reason ?? string.Empty : $"{Controller}: {Reason}";
    }

    // The whole read, on the worker: an attempt; after a failure one more, of a different controller; and only where
    // the locator named none either time, the domain's own name. One failure for the caller however many it met.
    private OperatorDirectoryMembership Read(
        string userSid, string? netBiosDomain, MembershipReadReport report, CancellationToken cancellationToken)
    {
        var first = Try(userSid, netBiosDomain, Discovery.Located, avoid: null, report, cancellationToken);
        if (first.Membership is { } answered)
            return answered;

        if (first.Controller is null)
        {
            _logger.LogWarning(
                "Membership read: no domain controller could be asked ({Reason}); asking the locator to discover again",
                first.Reason);
        }
        else
        {
            _logger.LogWarning(
                "Membership read: domain controller {Controller} failed ({Reason}); asking the locator to discover a different one",
                first.Controller, first.Reason);
        }

        var second = Try(userSid, netBiosDomain, Discovery.Rediscovered, avoid: first.Controller, report, cancellationToken);
        if (second.Membership is { } retried)
        {
            _logger.LogInformation(
                "Membership read: {First} failed and domain controller {Second} answered; the read succeeded and no failed read is counted",
                first.Controller ?? "the first discovery", second.Controller);
            return retried;
        }

        if (second.Controller is null)
        {
            _logger.LogWarning("Membership read: no second domain controller could be asked ({Reason})", second.Reason);
        }
        else
        {
            _logger.LogWarning(
                "Membership read: domain controller {Controller}, asked after the first failure, failed as well ({Reason})",
                second.Controller, second.Reason);
        }

        // Only where nothing that was asked has failed: the locator named no controller either time.
        Attempt? last = null;
        if (first.Controller is null && second.Controller is null)
        {
            _logger.LogWarning(
                "Membership read: no domain controller could be located on either attempt, so the domain's own name is asked, where Windows picks the controller - the read as it was made before a controller was located first");
            last = Try(userSid, netBiosDomain, Discovery.DomainName, avoid: null, report, cancellationToken);
            if (last.Membership is { } byName)
                return byName;

            _logger.LogWarning("Membership read: the read by the domain's own name failed as well ({Reason})", last.Reason);
        }

        Forget(netBiosDomain);

        var message = Describe(first, second, last);
        var cause = last?.Error ?? second.Error ?? first.Error;
        throw cause is null ? new DirectoryUnavailableException(message) : new DirectoryUnavailableException(message, cause);
    }

    // One attempt, in a command session of its own: the route lookups where the domain's mapping is not known yet,
    // then the two reads of the account. Throws only for the caller's cancellation; every other end is an Attempt.
    private Attempt Try(
        string userSid, string? netBiosDomain, Discovery discovery, string? avoid, MembershipReadReport report,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        report.AttemptStarted();

        // The controller being asked right now. Set only once the locator has named it, and cleared when its step is
        // done, so a locator that names none is never charged to the controller of the step before.
        string? asked = null;
        try
        {
            using var commands = _commandsFactory();
            using var registration = cancellationToken.Register(() =>
            {
                if (commands is ICancellableDirectoryCommands cancellable)
                    cancellable.RequestStop();
            });

            string? domain = null;
            if (netBiosDomain is not null && !_domainServers.TryGetValue(netBiosDomain, out domain))
            {
                // The route lookups, of a controller of the host's own domain. A mapping learned here is kept for a
                // second attempt: it is a fact about the forest, not about the controller that failed after it.
                var route = Locate(commands, domain: null, discovery, avoid, report, cancellationToken);
                if (route.Refusal is not null)
                    return new Attempt(null, null, route.Refusal, null);

                asked = route.Host;
                domain = SectionAccessGroupDirectory.ResolveDomainServer(commands, netBiosDomain, cancellationToken, asked);
                _domainServers[netBiosDomain] = domain;
                asked = null;
            }

            var account = Locate(commands, domain, discovery, avoid, report, cancellationToken);
            if (account.Refusal is not null)
                return new Attempt(null, null, account.Refusal, null);

            asked = account.Host;
            return new Attempt(ReadAccount(commands, userSid, asked ?? domain, cancellationToken), asked, null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            // A command stopped by the cancel can end in an error of its own. That is the cancel, not the directory
            // failing: it must not be counted as a failed read, and nothing is retried or forgotten for it.
            throw new OperationCanceledException("The membership read was cancelled.", ex, cancellationToken);
        }
        catch (DirectoryUnavailableException ex)
        {
            return new Attempt(null, asked, ex.Message, ex);
        }
        catch (Exception ex)
        {
            return new Attempt(null, asked, $"The directory lookup for the signed-in account failed: {ex.Message}", ex);
        }
    }

    // The server one step of an attempt names: the controller the locator names for domain (the host's own when null),
    // or - asking the domain's own name - none, where the step names the domain itself or no server. A refusal is why
    // the step has no controller to ask. Never the controller that has just failed: a locator that names it again is
    // refused, not asked a second time.
    private static (string? Host, string? Refusal) Locate(
        ISectionAccessDirectoryCommands commands, string? domain, Discovery discovery, string? avoid,
        MembershipReadReport report, CancellationToken cancellationToken)
    {
        if (discovery == Discovery.DomainName)
            return (null, null);

        var (host, error) = DomainControllerLocator.Locate(
            commands, domain, rediscover: discovery == Discovery.Rediscovered, cancellationToken);
        if (host is null)
            return (null, $"no domain controller of {domain ?? "the host's own domain"} could be located: {error}");

        if (avoid is not null && string.Equals(host, avoid, StringComparison.OrdinalIgnoreCase))
        {
            return (null,
                $"the locator, asked to discover again, named {host}, the domain controller that had just failed, so no other was asked");
        }

        report.Asking(host);
        return (host, null);
    }

    // The failure a read ends with: how many domain controllers were asked, and what each attempt met, in order.
    private static string Describe(Attempt first, Attempt second, Attempt? last)
    {
        var asked = (first.Controller is null ? 0 : 1) + (second.Controller is null ? 0 : 1);
        var summary = asked switch
        {
            2 => "2 domain controllers were asked and both failed.",
            1 => "1 domain controller was asked and failed.",
            _ => "No domain controller could be located.",
        };

        var text = $"{summary} First: {Sentence(first.Told)} Then: {Sentence(second.Told)}";
        return last is null ? text : $"{text} Last, by the domain's own name: {Sentence(last.Told)}";
    }

    private static string Sentence(string text)
    {
        var trimmed = text.Trim();
        return trimmed.EndsWith('.') ? trimmed : trimmed + ".";
    }

    // The two reads of the account, both from server.
    private static OperatorDirectoryMembership ReadAccount(
        ISectionAccessDirectoryCommands commands, string userSid, string? server, CancellationToken cancellationToken)
    {
        // The account, found by its SID, for its distinguished name only. Nothing constructed is
        // asked for here: an identity given as a SID is found by a subtree search, and Active
        // Directory refuses tokenGroups in any search that is not base-scope (kd-87).
        var lookup = new Dictionary<string, object?>
        {
            ["Identity"] = userSid,
            ["ErrorAction"] = "Stop",
        };
        var located = ReadExactlyOne(commands, WithServer(lookup, server), "The account lookup", cancellationToken);

        var distinguishedName = located.Text("DistinguishedName");
        if (string.IsNullOrWhiteSpace(distinguishedName))
            throw new DirectoryUnavailableException("The account lookup returned no distinguished name for the account.");

        // Its groups and enabled state, by a base-scope search at that name - the one search AD
        // computes tokenGroups in - from the same server. The filter keeps the read bound by SID: an
        // object at that name that is not this account matches nothing and fails below.
        var groupRead = new Dictionary<string, object?>
        {
            ["SearchBase"] = distinguishedName,
            ["SearchScope"] = "Base",
            ["LDAPFilter"] = $"(objectSid={ProtectedPrincipalService.EscapeLdapFilter(userSid)})",
            ["Properties"] = new[] { "tokenGroups", "Enabled" },
            ["ErrorAction"] = "Stop",
        };
        var account = ReadExactlyOne(commands, WithServer(groupRead, server), "The account's group read", cancellationToken);

        return FromAccount(account);
    }

    // One Get-ADUser read, under the caller's token through the cancellable overload where the session
    // has one; a cancel before or during it ends the lookup, so none starts after one. Exactly one
    // object and no error beside it, or it throws.
    private static DirectoryObject ReadExactlyOne(
        ISectionAccessDirectoryCommands commands, Dictionary<string, object?> parameters, string read,
        CancellationToken cancellationToken)
    {
        var result = commands.InvokeCancellable("Get-ADUser", parameters, cancellationToken);

        if (result.Error is not null)
            throw new DirectoryUnavailableException($"{read} failed: {result.Error}");

        var accounts = result.Rows.Where(row => row is not null).ToList();
        if (accounts.Count != 1)
        {
            throw new DirectoryUnavailableException(
                $"{read} returned {accounts.Count} objects; exactly one was expected.");
        }

        return accounts[0]!;
    }

    private static Dictionary<string, object?> WithServer(Dictionary<string, object?> parameters, string? server)
    {
        if (server is not null)
            parameters["Server"] = server;

        return parameters;
    }

    private void Forget(string? netBiosDomain)
    {
        if (netBiosDomain is not null)
            _domainServers.TryRemove(netBiosDomain, out _);
    }

    private static IEnumerable<object?> Items(object? value) => value switch
    {
        null => Array.Empty<object?>(),
        string or SecurityIdentifier or byte[] => new[] { value },
        IEnumerable many => many.Cast<object?>(),
        _ => new[] { value },
    };

    private static string? AsSid(object? item)
    {
        try
        {
            switch (item)
            {
                case SecurityIdentifier sid:
                    return sid.Value;
                case byte[] binary:
                    return new SecurityIdentifier(binary, 0).Value;
                default:
                    var text = item?.ToString();
                    if (string.IsNullOrWhiteSpace(text))
                        return null;

                    var parsed = new SecurityIdentifier(text);
                    return string.Equals(parsed.Value, text, StringComparison.OrdinalIgnoreCase) ? parsed.Value : null;
            }
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // NTAccount.Translate is the call WindowsPrincipal.IsInRole(string) makes, so the SID returned is
    // the one IsInRole tests. Not mapped -> null (IsInRole cannot grant through it either). Any other
    // failure propagates, and TranslateGroupName turns it into a lookup failure.
    private static string? TranslateWithLsa(string groupName)
    {
        try
        {
            return ((SecurityIdentifier)new NTAccount(groupName).Translate(typeof(SecurityIdentifier))).Value;
        }
        catch (IdentityNotMappedException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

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
/// <b>One domain controller is located and asked by name.</b> Every step of an attempt - the route lookups, of a
/// controller of the host's own domain, and the two reads of the account, of a controller of the account's domain -
/// names as <c>-Server</c> a host <see cref="DomainControllerLocator"/> located, so what an attempt ends with is one
/// controller's. A controller that has answered for a domain in an attempt is the one asked of that domain for the
/// rest of it: where the route's controller is of the account's domain, it is asked for the account too.
/// </para>
/// <para>
/// <b>A second controller is asked only when the first did not answer.</b> That is read from the failure's structure
/// (<see cref="DirectoryFailure"/>): the server could not be contacted, the connection failed, the request timed out,
/// or the attempt ran out of <see cref="FirstAttemptBound"/>. A controller that answers is believed, whatever it
/// answers: no such account, an attribute it would not give, a value that cannot be read are the read's failure,
/// said as that controller's answer, and nothing is asked of another - a second controller that has not yet heard of
/// a deletion must never be the one that answers for a deleted account. A failure this reading does not recognise is
/// treated the same way. A session that cannot be used at all is said as that and ends the read.
/// </para>
/// <para>
/// <b>The second attempt.</b> The locator is asked again for the domain of the controller that did not answer, and
/// for that domain only, once: a domain whose controller answered is not rediscovered. It is told to discard what it
/// remembers (<c>-ForceDiscover</c>) unless that was done for the domain less than <see cref="RediscoveryWindow"/>
/// ago by any read of this process - the memory is the operating system's, shared by every program on the server -
/// and inside that window it is asked without forcing, since what it remembers was just refreshed. Either way a
/// locator that names the controller that did not answer, or none, gets no second read. A read the second controller
/// answers is a successful read; where two controllers would disagree because a change has not replicated, the
/// answer is the one of the read that succeeded.
/// </para>
/// <para>
/// <b>The domain's own name</b> - where Windows picks the controller, the only way this read was made before - is
/// asked for a step only when the locator can name no controller for it and no controller has failed to answer, and
/// is logged as a warning. That keeps the read no worse than it was where the locator itself is what fails. It is
/// never used to go round a controller that did not answer: Windows would pick that controller again.
/// </para>
/// <para>
/// <b>Time.</b> The caller's token bounds the whole read. Inside it the first attempt has
/// <see cref="FirstAttemptBound"/>, half of the re-check's bound: a controller that has not answered by then is
/// asked to stop and is counted as not having answered, and the second attempt has the rest. The read does not wait
/// for the first attempt to stop, because a directory command that has been asked to stop is not known to return:
/// each attempt runs on a worker of its own, in a session of its own that its worker closes when its command
/// returns.
/// </para>
/// <para>
/// <b>One slot.</b> A read holds one of <see cref="MaxConcurrentLookups"/> slots from its admission until the read
/// and every attempt it started have really ended - the <see cref="AdSiteDirectory"/> rule, that a native worker
/// keeps its slot until it ends, so attempts that do not return cannot pile up: there are never more than two
/// workers to a slot, and a slot whose attempt never returns is never lent again. The caller's cancellation stops
/// the running command and starts no further command or attempt. A cancelled read is the caller's
/// <see cref="OperationCanceledException"/>, never a directory failure; a route it had read to the end before the
/// cancel is kept, and a lookup the cancel overtook is not.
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

    /// <summary>
    /// How long after one forced rediscovery of a domain the next is refused, for every read of this process. A
    /// read's whole bound: every read that was under way when a controller was replaced ends inside it, and is
    /// handed the replacement rather than forcing another.
    /// </summary>
    internal static readonly TimeSpan RediscoveryWindow = CircuitRevalidationSettings.LookupTimeout;

    private readonly Func<ISectionAccessDirectoryCommands> _commandsFactory;
    private readonly Func<string, string?> _translateName;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _admission = new(MaxConcurrentLookups, MaxConcurrentLookups);
    private readonly ConcurrentDictionary<string, string> _domainServers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ForcedRediscoveryLimit _rediscovery = new(RediscoveryWindow);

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

    /// <summary>
    /// The clock the first attempt's bound and the rediscovery window are measured on. A test sets its own; nothing
    /// else does.
    /// </summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// How long the first attempt may take before its controller is counted as not having answered: half of the
    /// re-check's bound. A read that answers takes a second or two and a refused connection fails at once, so a
    /// controller silent for half the bound is not answering; the other half is the second controller's, which has
    /// the same work to do and a discovery besides.
    /// </summary>
    internal TimeSpan FirstAttemptBound { get; init; } = CircuitRevalidationSettings.LookupTimeout / 2;

    /// <summary>How many of the <see cref="MaxConcurrentLookups"/> slots are free right now, for a test to see what is held.</summary>
    internal int FreeSlots => _admission.CurrentCount;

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
        var slot = new Slot(_admission);
        try
        {
            report.Begin();
            return await ReadAsync(userSid, netBiosDomain, report, slot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Leave();
        }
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

    // The read's one admission slot, given back when the read and every attempt it started have really ended. An
    // attempt the read gave up on goes on holding it until its command returns.
    private sealed class Slot(SemaphoreSlim admission)
    {
        private int _holders = 1;

        public void Enter() => Interlocked.Increment(ref _holders);

        public void Leave()
        {
            if (Interlocked.Decrement(ref _holders) == 0)
                admission.Release();
        }
    }

    // A domain controller the locator named: its host, the domain the locator was asked for (null: the host's own) and
    // the domain the locator said the controller is of, where it said.
    private sealed record Controller(string Host, string? AskedDomain, string? Domain)
    {
        // What a forced rediscovery of this controller's domain is counted under.
        public string DomainKey => Domain ?? AskedDomain ?? string.Empty;
    }

    // How an attempt ended.
    private enum Ending
    {
        // The account was read.
        Answered,

        // A controller answered, and its answer is the read's failure; or the read by the domain's own name failed.
        Failed,

        // The controller being asked could not be reached or did not answer, or the attempt ran out of its time.
        DidNotAnswer,

        // After a controller that did not answer: the locator named that controller again, or none.
        NoOtherController,

        // The session itself could not be used.
        SessionUnavailable,
    }

    // One attempt's end. Controller is the one being asked when it ended; null where none was. Said is the attempt's
    // part of the read's failure, in full; Shape is the kind of failure from its structure alone, for the log.
    private sealed record Attempt(
        Ending Ending, OperatorDirectoryMembership? Membership, Controller? Controller, MembershipAskPurpose Purpose,
        string Said, string Shape, Exception? Error);

    // What an attempt is asking right now, shared by its worker and by the read, which may give the attempt up.
    private sealed class Progress
    {
        private readonly object _sync = new();
        private Controller? _controller;
        private MembershipAskPurpose _purpose;
        private int? _ask;

        public void Asking(Controller? controller, MembershipAskPurpose purpose, int ask)
        {
            lock (_sync)
            {
                _controller = controller;
                _purpose = purpose;
                _ask = ask;
            }
        }

        public void Done()
        {
            lock (_sync)
            {
                _controller = null;
                _ask = null;
            }
        }

        public (Controller? Controller, MembershipAskPurpose Purpose, int? Ask) Current
        {
            get
            {
                lock (_sync)
                    return (_controller, _purpose, _ask);
            }
        }
    }

    // The whole read: an attempt; and only where its controller did not answer, one more, of a different controller.
    // One failure for the caller however many controllers it met.
    private async Task<OperatorDirectoryMembership> ReadAsync(
        string userSid, string? netBiosDomain, MembershipReadReport report, Slot slot, CancellationToken cancellationToken)
    {
        var first = await AttemptAsync(userSid, netBiosDomain, notAnswering: null, FirstAttemptBound, report, slot, cancellationToken)
            .ConfigureAwait(false);
        if (first.Membership is { } answered)
            return answered;

        if (first.Ending != Ending.DidNotAnswer)
            throw Failure(netBiosDomain, report, first, second: null);

        if (first.Controller is null)
        {
            _logger.LogWarning(
                "Membership read: the first attempt ran out of its time while no domain controller was being asked ({Shape}); the locator is asked again",
                first.Shape);
        }
        else
        {
            _logger.LogWarning(
                "Membership read: domain controller {Controller}, asked for {Purpose}, did not answer ({Shape}); a second domain controller is asked",
                first.Controller.Host, Said(first.Purpose), first.Shape);
        }

        var second = await AttemptAsync(userSid, netBiosDomain, first, bound: null, report, slot, cancellationToken)
            .ConfigureAwait(false);
        if (second.Membership is { } retried)
        {
            _logger.LogInformation(
                "Membership read: {First} did not answer and domain controller {Second} answered; the read succeeded and no failed read is counted",
                first.Controller?.Host ?? "the first attempt", second.Controller?.Host ?? "the one Windows picked");
            return retried;
        }

        throw Failure(netBiosDomain, report, first, second);
    }

    // The read's failure: what was asked of whom, then each attempt's own account in full. The attempt that ended the
    // read is logged by its kind only: the full text goes where a failed read's text always went, to the caller.
    private DirectoryUnavailableException Failure(string? netBiosDomain, MembershipReadReport report, Attempt first, Attempt? second)
    {
        Forget(netBiosDomain);

        var last = second ?? first;
        switch (last.Ending)
        {
            case Ending.DidNotAnswer:
                _logger.LogWarning(
                    "Membership read: domain controller {Controller}, asked second for {Purpose}, did not answer either ({Shape})",
                    last.Controller?.Host ?? "the one Windows picked", Said(last.Purpose), last.Shape);
                break;
            case Ending.NoOtherController:
                _logger.LogWarning("Membership read: no second domain controller was asked ({Shape})", last.Shape);
                break;
            case Ending.SessionUnavailable:
                _logger.LogWarning(
                    "Membership read: the directory session could not be used ({Shape}); no domain controller was asked for it",
                    last.Shape);
                break;
            default:
                if (last.Controller is null)
                {
                    _logger.LogWarning(
                        "Membership read: the read failed with no located domain controller being asked ({Shape})", last.Shape);
                }
                else
                {
                    _logger.LogWarning(
                        "Membership read: domain controller {Controller} answered for {Purpose} with a failure ({Shape}); a domain controller that answers is not asked again of another",
                        last.Controller.Host, Said(last.Purpose), last.Shape);
                }

                break;
        }

        var said = second is null ? first.Said : $"{first.Said} {second.Said}";
        var message = $"{report.Describe()} {said}";
        return last.Error is null ? new DirectoryUnavailableException(message) : new DirectoryUnavailableException(message, last.Error);
    }

    // One attempt on a worker of its own. With a bound, the read stops waiting when it runs out: the attempt is asked
    // to stop and is not waited for, and whatever controller it was asking is counted as not having answered.
    private async Task<Attempt> AttemptAsync(
        string userSid, string? netBiosDomain, Attempt? notAnswering, TimeSpan? bound, MembershipReadReport report, Slot slot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The attempt's own token: the caller's cancel, or the read giving the attempt up. The attempt can outlive this
        // method, so the source is released when the attempt's worker ends, not here.
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var progress = new Progress();
        var rediscover = notAnswering?.Controller;
        Task<Attempt> worker;

        slot.Enter();
        try
        {
            worker = Task.Factory.StartNew(() =>
            {
                try
                {
                    return Try(userSid, netBiosDomain, rediscover, progress, report, attempt.Token);
                }
                finally
                {
                    slot.Leave();
                }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, WorkerScheduler);
        }
        catch
        {
            slot.Leave();
            attempt.Dispose();
            throw;
        }

        _ = worker.ContinueWith(task =>
        {
            _ = task.Exception;
            attempt.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            return bound is { } limit
                ? await worker.WaitAsync(limit, Clock, cancellationToken).ConfigureAwait(false)
                : await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // An attempt that ended just as its time ran out is taken at its own word.
            return worker.IsCompletedSuccessfully
                ? await worker.ConfigureAwait(false)
                : GiveUp(attempt, progress, report, bound.GetValueOrDefault());
        }
    }

    // The attempt's time ran out. What it was asking is settled first, so nothing the attempt does later can change
    // what the read says of it; then it is asked to stop, which is never waited for.
    private static Attempt GiveUp(CancellationTokenSource attempt, Progress progress, MembershipReadReport report, TimeSpan bound)
    {
        var (controller, purpose, ask) = progress.Current;
        if (ask is { } index)
            report.Settle(index, MembershipAskState.DidNotAnswer);

        try
        {
            attempt.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The attempt ended as its time ran out, and its worker has released the source.
        }

        var seconds = $"{bound.TotalSeconds:0} seconds";
        var said = controller is null
            ? $"The first attempt was given up after {seconds}, the time it is given, while no domain controller was being asked."
            : $"{controller.Host} had not answered after {seconds}, the time the first domain controller is given.";
        return new Attempt(Ending.DidNotAnswer, null, controller, purpose, said, $"no answer within {seconds}", null);
    }

    // One attempt, in a command session of its own: the route lookups where the domain's mapping is not known yet,
    // then the two reads of the account. Throws only for a cancel of its token; every other end is an Attempt.
    // notAnswering is the controller the attempt before found not answering: it is never asked again.
    private Attempt Try(
        string userSid, string? netBiosDomain, Controller? notAnswering, Progress progress, MembershipReadReport report,
        CancellationToken cancellationToken)
    {
        // Why a step is asked by the domain's own name, where one is: the locator's own words, for the read's failure.
        var unlocated = string.Empty;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var commands = OpenSession();
            using var registration = commands.StopWhenCancelled(cancellationToken);
            var rediscovered = false;

            Controller? route = null;
            string? domain = null;
            if (netBiosDomain is not null && !_domainServers.TryGetValue(netBiosDomain, out domain))
            {
                // The route lookups, of a controller of the host's own domain. A mapping learned here is kept for a
                // second attempt: it is a fact about the forest, not about a controller that fails after it.
                var located = Locate(
                    commands, askedDomain: null, MembershipAskPurpose.Route, notAnswering, ref rediscovered, ref unlocated,
                    cancellationToken);
                if (located.Ended is { } ended)
                    return ended;

                route = located.Controller;
                progress.Asking(route, MembershipAskPurpose.Route, report.Asking(route?.Host, MembershipAskPurpose.Route));
                domain = SectionAccessGroupDirectory.ResolveDomainServer(commands, netBiosDomain, cancellationToken, route?.Host);
                _domainServers[netBiosDomain] = domain;
                Settle(progress, report, MembershipAskState.Answered);
            }

            // A controller that has just answered for the account's own domain is the one asked for the account: it is
            // known to answer, and the locator, asked again, could name another that does not.
            Controller? account;
            if (route is { Domain: { } routeDomain } && domain is not null
                && string.Equals(routeDomain, domain, StringComparison.OrdinalIgnoreCase))
            {
                account = route with { AskedDomain = domain };
            }
            else
            {
                var located = Locate(
                    commands, domain, MembershipAskPurpose.Account, notAnswering, ref rediscovered, ref unlocated, cancellationToken);
                if (located.Ended is { } ended)
                    return ended;

                account = located.Controller;
            }

            progress.Asking(account, MembershipAskPurpose.Account, report.Asking(account?.Host, MembershipAskPurpose.Account));
            var membership = ReadAccount(commands, userSid, account?.Host ?? domain, cancellationToken);
            Settle(progress, report, MembershipAskState.Answered);
            return new Attempt(Ending.Answered, membership, account, MembershipAskPurpose.Account, string.Empty, string.Empty, null);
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
        catch (Exception ex)
        {
            return Ended(ex, unlocated, progress, report);
        }
    }

    // The attempt's command session. A factory that cannot make one is the session failing, as a runspace that
    // cannot be opened is.
    private ISectionAccessDirectoryCommands OpenSession()
    {
        try
        {
            return _commandsFactory();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DirectorySessionException)
        {
            throw new DirectorySessionException(ex);
        }
    }

    private static void Settle(Progress progress, MembershipReadReport report, MembershipAskState state)
    {
        if (progress.Current.Ask is { } ask)
            report.Settle(ask, state);

        progress.Done();
    }

    // How an attempt that threw ended, read from the failure's structure: the session, a controller that did not
    // answer, or - for everything else - an answer that is the read's failure.
    private static Attempt Ended(Exception error, string unlocated, Progress progress, MembershipReadReport report)
    {
        var (controller, purpose, ask) = progress.Current;
        var kind = DirectoryFailure.Read(error);
        var shape = DirectoryFailure.Shape(error);

        if (kind == DirectoryFailureKind.SessionUnavailable)
        {
            return new Attempt(
                Ending.SessionUnavailable, null, null, purpose,
                $"The directory session could not be used: {Sentence(error.Message)}", shape, error);
        }

        var didNotAnswer = kind == DirectoryFailureKind.DidNotAnswer;
        if (ask is { } index)
            report.Settle(index, didNotAnswer ? MembershipAskState.DidNotAnswer : MembershipAskState.AnsweredWithFailure);

        var reason = Sentence(error is DirectoryUnavailableException
            ? error.Message
            : $"The directory lookup for the signed-in account failed: {error.Message}");

        if (ask is null)
        {
            return new Attempt(
                Ending.Failed, null, null, purpose, $"The read failed before a domain controller was asked: {reason}", shape, error);
        }

        // By the domain's own name there is no controller to tell apart from another, so the step's failure is the
        // read's, whatever its kind.
        if (controller is null)
        {
            return new Attempt(
                Ending.Failed, null, null, purpose,
                $"{unlocated}Asked by the domain's own name, where Windows picks the domain controller, the read failed: {reason}",
                shape, error);
        }

        return didNotAnswer
            ? new Attempt(Ending.DidNotAnswer, null, controller, purpose, $"{controller.Host} did not answer: {reason}", shape, error)
            : new Attempt(Ending.Failed, null, controller, purpose, $"{controller.Host} answered: {reason}", shape, error);
    }

    // The controller one step of an attempt asks: the one the locator names for askedDomain (the host's own when
    // null); or none, where the locator names none and no controller has failed to answer, and the step asks the
    // domain's own name. After a controller that did not answer, the locator is told to discover again - for that
    // controller's domain only, once in the attempt, and forced only where the limit allows - and a locator that
    // names that controller again, or none, ends the attempt: it is never asked a second time.
    private (Controller? Controller, Attempt? Ended) Locate(
        ISectionAccessDirectoryCommands commands, string? askedDomain, MembershipAskPurpose purpose, Controller? notAnswering,
        ref bool rediscovered, ref string unlocated, CancellationToken cancellationToken)
    {
        var domainSaid = askedDomain ?? "the host's own domain";

        // Discovered again only for the domain of the controller that did not answer, and once in the attempt; told to
        // discard what Windows remembers only where no read of this process did that for the domain a moment ago.
        var again = notAnswering is not null && !rediscovered
            && string.Equals(notAnswering.AskedDomain, askedDomain, StringComparison.OrdinalIgnoreCase);
        var force = again && _rediscovery.TryTake(notAnswering!.DomainKey, Clock);
        if (again)
        {
            rediscovered = true;
            if (force)
            {
                _logger.LogInformation(
                    "Membership read: Windows is told to discard the domain controller it remembers for {Domain} and discover another, which affects every program on this server; done at most once in {Seconds:0} seconds for a domain",
                    domainSaid, RediscoveryWindow.TotalSeconds);
            }
            else
            {
                _logger.LogInformation(
                    "Membership read: Windows was told to discover another domain controller for {Domain} less than {Seconds:0} seconds ago, so the locator is asked without discarding what it remembers",
                    domainSaid, RediscoveryWindow.TotalSeconds);
            }
        }

        var answer = DomainControllerLocator.Locate(commands, askedDomain, force, cancellationToken);
        if (answer.Host is null)
        {
            var why = Sentence(answer.Error ?? "the locator named no domain controller");
            var shape = answer.Cause is { } cause ? DirectoryFailure.Shape(cause) : "no domain controller named";

            if (answer.Cause is { } failed && DirectoryFailure.Read(failed) == DirectoryFailureKind.SessionUnavailable)
            {
                return (null, new Attempt(
                    Ending.SessionUnavailable, null, null, purpose, $"The directory session could not be used: {why}", shape, failed));
            }

            if (notAnswering is not null)
            {
                return (null, new Attempt(
                    Ending.NoOtherController, null, null, purpose,
                    $"The locator, asked again, named no domain controller of {domainSaid} ({why.TrimEnd('.')}), so no second domain controller was asked.",
                    $"the locator named none: {shape}", answer.Cause));
            }

            _logger.LogWarning(
                "Membership read: no domain controller of {Domain} could be located ({Shape}), so the domain's own name is asked, where Windows picks the controller - the read as it was made before a controller was located first",
                domainSaid, shape);
            unlocated += $"No domain controller of {domainSaid} could be located: {why} ";
            return (null, null);
        }

        if (notAnswering is not null && string.Equals(answer.Host, notAnswering.Host, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new Attempt(
                Ending.NoOtherController, null, null, purpose,
                $"The locator, asked again, named {answer.Host} once more, so no second domain controller was asked.",
                $"the locator named {answer.Host} again", null));
        }

        return (new Controller(answer.Host, askedDomain, answer.Domain), null);
    }

    private static string Said(MembershipAskPurpose purpose) =>
        purpose == MembershipAskPurpose.Route ? "the route to the account's domain" : "the account";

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

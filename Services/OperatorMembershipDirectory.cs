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
/// <b>The controller asked first is the one believed.</b> Whatever the first attempt ends with while the caller is
/// still waiting is the read's result: a membership, or the controller's own failure - no such account, an attribute
/// it would not give, a value that cannot be read - said as that controller's answer. A failure
/// <see cref="DirectoryFailure"/> does not recognise is taken as its answer too, and said as that. Nothing a second
/// controller answers takes its place, even one that answered earlier: a controller that has not yet heard of a
/// deletion must never be the one that answers for a deleted account while the first can still say so. A session
/// that cannot be used at all is said as that and ends the read.
/// </para>
/// <para>
/// <b>A second controller is asked in two cases, and there are never more than two attempts.</b> At once, where the
/// first did not answer - the server could not be contacted, the connection failed, the request timed out
/// (<see cref="DirectoryFailure"/>, read from the failure's structure) - and then the second's result is the read's.
/// And as well as the first, where the first attempt has not ended <see cref="SecondControllerAfter"/> into the
/// read: the first goes on for as long as the caller waits, and what the second answers meanwhile is held, not
/// returned (<see cref="MembershipReadReport.HeldAnswer"/>). A held answer becomes the read's only if the first then
/// ends without having answered, or if the caller - who alone knows when the read's time is up - takes it because
/// the first is still silent then. A second attempt that can ask no other controller concludes nothing: the first
/// goes on.
/// </para>
/// <para>
/// <b>The second attempt</b> goes round what the first was asking. Where that is a controller the locator named, the
/// locator is asked again for the same domain, once, through <see cref="ForcedRediscoveryLimit"/>: told to discard
/// what it remembers (<c>-ForceDiscover</c>) unless a forced discovery of that domain named a controller less than
/// <see cref="RediscoveryWindow"/> ago - the memory is the operating system's, shared by every program on the server
/// - and handed the result of one that is under way for another read rather than beginning a second. A locator that
/// names the same controller again, or none, ends the attempt, and that controller is asked by no later step of it
/// either. Where the first was asking a domain's own name, the locator is asked again as it was, never forced: it
/// had named no controller to discard. A domain whose controller has answered is not rediscovered.
/// </para>
/// <para>
/// <b>The domain's own name</b> - where Windows picks the controller - is asked for a step only when the locator can
/// name no controller for it, and is logged as a warning. It is never used to go round a controller that has not
/// answered where Windows could pick that controller again: in a second attempt it is asked only of a domain known
/// to be another than that controller's.
/// </para>
/// <para>
/// <b>Time.</b> The caller's token bounds the whole read, and both attempts with it: nothing here ends the first
/// attempt sooner. <see cref="SecondControllerAfter"/> only decides when a second controller is sought beside it.
/// Each attempt runs on a worker of its own, in a session of its own that its worker closes when its command
/// returns.
/// </para>
/// <para>
/// <b>When the read ends</b> - with a result, a failure or the caller's cancel - whichever attempt is still running
/// is asked to stop and is not waited for, because a directory command that has been asked to stop is not known to
/// return. From that moment it writes nothing: the report, the route mapping and the log take nothing from an
/// attempt of a read that has ended, whatever its command returns later.
/// </para>
/// <para>
/// <b>One slot.</b> A read holds one of <see cref="MaxConcurrentLookups"/> slots from its admission until the read
/// and every attempt it started have really ended - the <see cref="AdSiteDirectory"/> rule, that a native worker
/// keeps its slot until it ends, so attempts that do not return cannot pile up: there are never more than two
/// workers to a slot, and a slot whose attempt never returns is never lent again. A read that gets no slot in its
/// caller's time says so, in its report and in one warning, with how long the oldest slot has been held. A
/// cancelled read is the caller's <see cref="OperationCanceledException"/>, never a directory failure; a route it
/// had read to the end before the cancel is kept, and a lookup the cancel overtook is not.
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
    /// How long after a forced rediscovery of a domain has named a controller the next is refused, for every read
    /// of this process. A read's whole bound: every read that was under way when a controller was replaced ends
    /// inside it, and is handed the replacement rather than forcing another.
    /// </summary>
    internal static readonly TimeSpan RediscoveryWindow = CircuitRevalidationSettings.LookupTimeout;

    private readonly Func<ISectionAccessDirectoryCommands> _commandsFactory;
    private readonly Func<string, string?> _translateName;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _admission = new(MaxConcurrentLookups, MaxConcurrentLookups);
    private readonly ConcurrentDictionary<string, string> _domainServers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ForcedRediscoveryLimit _rediscovery = new(RediscoveryWindow);

    // When each slot now held was taken, so that a read that gets none can say how long the oldest has been held.
    private readonly object _slotsSync = new();
    private readonly List<DateTimeOffset> _slotsTaken = [];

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
    /// The clock the read's time, the rediscovery window and a slot's age are measured on. A test sets its own;
    /// nothing else does.
    /// </summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// How far into a read a second domain controller is sought beside a first attempt that has not ended: half of
    /// the re-check's bound. A read that answers takes a second or two, so an attempt still running then is out of
    /// the ordinary; and the second controller has the same work to do with a discovery before it, which can itself
    /// take most of a minute, so it is given the other half. The first attempt is not ended by it: sooner would
    /// replace the controller Windows remembers, for every program on the server, on account of a read that is
    /// merely slow, and later would leave the second no time to answer.
    /// </summary>
    internal TimeSpan SecondControllerAfter { get; init; } = CircuitRevalidationSettings.LookupTimeout / 2;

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

        cancellationToken.ThrowIfCancellationRequested();
        var admission = _admission.WaitAsync(cancellationToken);
        var waited = !admission.IsCompleted;
        if (waited)
        {
            // Every slot is held. Until the read gets one its report says so, in words that are right whenever they
            // are read: a caller whose time runs out during the wait reads them then.
            report.Waiting(WaitingForASlot);
        }

        try
        {
            await admission.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (waited)
        {
            // One warning, so that slots held by commands that do not return are in the log as the cause.
            _logger.LogWarning(
                "Membership read: given up before it began, because {Why}. A slot is held until every directory command of its read has returned, so a command that never returns keeps one until the app pool is recycled",
                WaitingForASlot());
            throw;
        }

        var read = new Read(this, userSid, netBiosDomain, report);
        try
        {
            report.Begin();
            var membership = await ReadAsync(read, cancellationToken).ConfigureAwait(false);
            report.DropHeldAnswer();
            return membership;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave the read up. What a second controller answered meanwhile stays in the report: the
            // caller knows whether it was the read's time that ran out.
            throw;
        }
        catch
        {
            report.DropHeldAnswer();
            throw;
        }
        finally
        {
            read.End();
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

    // What a read that has no slot yet is waiting for, as things stand at the moment this is asked: how many slots
    // are held, and for how long the oldest has been.
    private string WaitingForASlot()
    {
        int held;
        var oldest = TimeSpan.Zero;
        lock (_slotsSync)
        {
            held = _slotsTaken.Count;
            if (held > 0)
                oldest = Clock.GetUtcNow() - _slotsTaken.Min();
        }

        var waiting = $"the read was still waiting for one of the {MaxConcurrentLookups} membership-read slots";
        return held == 0 ? waiting : $"{waiting}: {held} were held by earlier reads, the oldest for {oldest.TotalSeconds:0} seconds";
    }

    // The read's one admission slot, given back when the read and every attempt it started have really ended. An
    // attempt that outlives its read goes on holding it until its command returns.
    private sealed class Slot
    {
        private readonly OperatorMembershipDirectory _owner;
        private readonly DateTimeOffset _taken;
        private int _holders = 1;

        public Slot(OperatorMembershipDirectory owner)
        {
            _owner = owner;
            _taken = owner.Clock.GetUtcNow();
            lock (owner._slotsSync)
                owner._slotsTaken.Add(_taken);
        }

        public void Enter() => Interlocked.Increment(ref _holders);

        public void Leave()
        {
            if (Interlocked.Decrement(ref _holders) != 0)
                return;

            lock (_owner._slotsSync)
                _owner._slotsTaken.Remove(_taken);

            _owner._admission.Release();
        }
    }

    // One read: what its attempts share, and the gate that closes when it ends. An attempt writes to the report, to
    // the route mapping and to the log only through here, and only while the read is open and the attempt itself has
    // not been cancelled - so nothing an attempt's command returns after the read has ended reaches any of them.
    private sealed class Read
    {
        private readonly OperatorMembershipDirectory _owner;
        private readonly object _sync = new();
        private readonly List<CancellationTokenSource> _attempts = [];
        private bool _closed;
        private string? _domain;

        public Read(OperatorMembershipDirectory owner, string userSid, string? netBiosDomain, MembershipReadReport report)
        {
            _owner = owner;
            UserSid = userSid;
            NetBiosDomain = netBiosDomain;
            Report = report;
            Slot = new Slot(owner);
        }

        public string UserSid { get; }

        public string? NetBiosDomain { get; }

        public MembershipReadReport Report { get; }

        public Slot Slot { get; }

        // The DNS name of the account's domain where this read, or an earlier one, has learned it. What this read
        // has once had stands for both its attempts, whatever another read does to the shared mapping meanwhile.
        public bool TryRoute(out string? domain)
        {
            lock (_sync)
            {
                if (_domain is null && NetBiosDomain is not null && _owner._domainServers.TryGetValue(NetBiosDomain, out var known))
                    _domain = known;

                domain = _domain;
                return domain is not null;
            }
        }

        public void Learn(string domain, CancellationToken attempt)
        {
            lock (_sync)
            {
                if (_closed || attempt.IsCancellationRequested || NetBiosDomain is null)
                    return;

                _domain = domain;
                _owner._domainServers[NetBiosDomain] = domain;
            }
        }

        // An ask is put in the report, or the attempt stops here: one that has been cancelled asks nothing more.
        public int Asking(string? controller, MembershipAskPurpose purpose, CancellationToken attempt)
        {
            lock (_sync)
            {
                if (_closed || attempt.IsCancellationRequested)
                    throw new OperationCanceledException(attempt);

                return Report.Asking(controller, purpose);
            }
        }

        public void Settle(int ask, MembershipAskState state, CancellationToken attempt)
        {
            lock (_sync)
            {
                if (!_closed && !attempt.IsCancellationRequested)
                    Report.Settle(ask, state);
            }
        }

        public void Log(CancellationToken attempt, Action<ILogger> write)
        {
            lock (_sync)
            {
                if (!_closed && !attempt.IsCancellationRequested)
                    write(_owner._logger);
            }
        }

        public void Track(CancellationTokenSource attempt)
        {
            lock (_sync)
                _attempts.Add(attempt);
        }

        // From here on no attempt of this read writes anything.
        public void Close()
        {
            lock (_sync)
                _closed = true;
        }

        // The read is over: closed, every attempt still running asked to stop - never waited for - and the read's
        // own hold on its slot given up.
        public void End()
        {
            CancellationTokenSource[] attempts;
            lock (_sync)
            {
                _closed = true;
                attempts = _attempts.ToArray();
            }

            foreach (var attempt in attempts)
            {
                try
                {
                    attempt.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The attempt has ended, and its worker has released the source.
                }
            }

            Slot.Leave();
        }
    }

    // A domain controller the locator named: its host, the domain the locator was asked for (null: the host's own) and
    // the domain the locator said the controller is of, where it said.
    private sealed record Controller(string Host, string? AskedDomain, string? Domain);

    // What a second attempt goes round: the controller the first attempt was asking, or - with no host - the domain
    // whose own name it was asking. Request is what the locator had been asked for it (null: the host's own domain).
    private sealed record Avoid(string? Host, string? Request, string? Domain, MembershipAskPurpose Purpose)
    {
        // What a forced rediscovery of this controller's domain is counted under: the domain's name as the locator
        // gave it. Where the locator gives none, every domain is counted as one, since the host's own domain and the
        // same domain asked by its name could not be told apart and would be counted twice.
        public string Key => Domain ?? string.Empty;

        // Whether a domain asked by name is known to be another than this controller's. A controller located for a
        // named domain is of that domain; the host's own domain has no name here unless the locator gave one.
        public bool IsOfAnotherDomainThan(string? request)
        {
            var own = Domain ?? Request;
            return own is not null && request is not null && !string.Equals(own, request, StringComparison.OrdinalIgnoreCase);
        }

        public static Avoid? From(Doing doing) => doing.Stage != Stage.Asking ? null
            : doing.Controller is { } controller ? Of(controller, doing.Purpose)
            : new Avoid(null, doing.Request, null, doing.Purpose);

        public static Avoid Of(Controller controller, MembershipAskPurpose purpose) =>
            new(controller.Host, controller.AskedDomain, controller.Domain, purpose);
    }

    // How an attempt ended.
    private enum Ending
    {
        // The account was read.
        Answered,

        // A controller answered, and its answer is the read's failure; or a failure that is taken as its answer; or
        // the read by the domain's own name failed.
        Failed,

        // The controller being asked could not be reached, or the connection to it failed.
        DidNotAnswer,

        // A second attempt that could ask no other controller: the locator named the same one again, or none.
        NoOtherController,

        // The session itself could not be used.
        SessionUnavailable,
    }

    // One attempt's end. Controller is the one being asked when it ended; null where none was. Said is the attempt's
    // part of the read's failure, in full; Shape is the kind of failure from its structure alone, for the log.
    private sealed record Attempt(
        Ending Ending, OperatorDirectoryMembership? Membership, Controller? Controller, MembershipAskPurpose Purpose,
        string Said, string Shape, Exception? Error, bool Unrecognised = false);

    // What an attempt is doing.
    private enum Stage
    {
        // Nothing yet, or between two steps.
        Between,

        // Waiting for the locator to name a controller.
        Locating,

        // Waiting for a controller, or for a domain's own name, to answer.
        Asking,
    }

    // What an attempt is doing right now. Request is what the locator is, or was, asked for: null, the host's own
    // domain.
    private readonly record struct Doing(Stage Stage, Controller? Controller, string? Request, MembershipAskPurpose Purpose, int? Ask);

    // What an attempt is doing right now, shared by its worker and by the read, which looks when it seeks a second
    // controller.
    private sealed class Progress
    {
        private readonly object _sync = new();
        private Doing _doing = new(Stage.Between, null, null, MembershipAskPurpose.Route, null);

        public void Locating(string? request, MembershipAskPurpose purpose)
        {
            lock (_sync)
                _doing = new Doing(Stage.Locating, null, request, purpose, null);
        }

        public void Asking(Controller? controller, string? request, MembershipAskPurpose purpose, int ask)
        {
            lock (_sync)
                _doing = new Doing(Stage.Asking, controller, request, purpose, ask);
        }

        public void Done()
        {
            lock (_sync)
                _doing = _doing with { Stage = Stage.Between, Ask = null };
        }

        public Doing Current
        {
            get
            {
                lock (_sync)
                    return _doing;
            }
        }
    }

    // An attempt under way: its worker, and what it is doing.
    private sealed record Running(Task<Attempt> Worker, Progress Progress);

    // The whole read. The first attempt runs for as long as the caller waits. A second is started when the first
    // ends with its controller not having answered, or beside the first when that has not ended some way into the
    // read - whichever comes first, and once. Whatever the first ends with, other than its controller not having
    // answered, is the read's result; only then, or never, does the second's count.
    private async Task<OperatorDirectoryMembership> ReadAsync(Read read, CancellationToken cancellationToken)
    {
        var first = Start(read, avoid: null, cancellationToken);
        Running? second = null;
        Attempt? secondEnd = null;

        // Whether the report already says how the second attempt ended, as it does for one that ended while the
        // first was still running.
        var secondSaid = false;

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var soughtAfter = Task.Delay(SecondControllerAfter, Clock, timer.Token);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var awaited = second is null ? new Task[] { first.Worker, soughtAfter }
                    : secondEnd is null ? new Task[] { first.Worker, second.Worker }
                    : new Task[] { first.Worker };
                await Task.WhenAny(awaited).WaitAsync(cancellationToken).ConfigureAwait(false);

                if (first.Worker.IsCompleted)
                {
                    // Throws for the caller's cancel, the only thing that cancels an attempt of a read still open.
                    var firstEnd = await first.Worker.ConfigureAwait(false);
                    if (firstEnd.Ending != Ending.DidNotAnswer)
                        return Conclude(read, firstEnd, secondEnd, secondSaid);

                    if (second is null)
                    {
                        _logger.LogWarning(
                            "Membership read: domain controller {Controller}, asked for {Purpose}, did not answer ({Shape}); a second domain controller is asked",
                            firstEnd.Controller?.Host, Said(firstEnd.Purpose), firstEnd.Shape);
                        second = Start(read, firstEnd.Controller is { } silent ? Avoid.Of(silent, firstEnd.Purpose) : null, cancellationToken);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Membership read: domain controller {Controller}, asked for {Purpose}, did not answer ({Shape}); the second domain controller, sought {Seconds:0} seconds into the read, decides it",
                            firstEnd.Controller?.Host, Said(firstEnd.Purpose), firstEnd.Shape, SecondControllerAfter.TotalSeconds);
                    }

                    secondEnd ??= await second.Worker.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (secondEnd.Membership is { } retried)
                    {
                        _logger.LogInformation(
                            "Membership read: {First} did not answer and domain controller {Second} answered; the read succeeded and no failed read is counted",
                            firstEnd.Controller?.Host ?? "the first attempt", secondEnd.Controller?.Host ?? "the one Windows picked");
                        return retried;
                    }

                    throw Failure(read, firstEnd, secondEnd, secondSaid);
                }

                if (second is null)
                {
                    if (!soughtAfter.IsCompletedSuccessfully)
                        continue;

                    var doing = first.Progress.Current;
                    var said = SaidOf(doing, read.Report);
                    read.Report.Remark($"{said}, so a second domain controller was sought as well.");
                    _logger.LogWarning(
                        "Membership read: {Doing}; a second domain controller is sought as well, and the first attempt is still waited for",
                        said);
                    second = Start(read, Avoid.From(doing), cancellationToken);
                    continue;
                }

                if (secondEnd is null && second.Worker.IsCompleted)
                {
                    secondEnd = await second.Worker.ConfigureAwait(false);
                    secondSaid = true;
                    if (secondEnd.Membership is { } held)
                    {
                        // Held, not returned: the controller asked first may still answer, and is the one believed.
                        read.Report.Hold(held);
                        _logger.LogInformation(
                            "Membership read: domain controller {Second} answered while the first attempt has not ended; its answer is held, and is the read's only if the first does not answer",
                            secondEnd.Controller?.Host ?? "the one Windows picked");
                    }
                    else
                    {
                        // Nothing is concluded from it: the first attempt goes on.
                        read.Report.Remark(secondEnd.Said);
                        LogSecond(secondEnd, "the first attempt is still waited for");
                    }
                }
            }
        }
        finally
        {
            timer.Cancel();
        }
    }

    // The first attempt ended with something other than its controller not having answered: that is the read's
    // result, whatever a second controller has answered meanwhile.
    private OperatorDirectoryMembership Conclude(Read read, Attempt first, Attempt? second, bool secondSaid)
    {
        if (first.Membership is not { } answered)
            throw Failure(read, first, second, secondSaid);

        if (second?.Membership is not null)
        {
            _logger.LogInformation(
                "Membership read: domain controller {First} answered after domain controller {Second} had; the one asked first is the one believed, so what the second answered is not used",
                first.Controller?.Host ?? "the one Windows picked", second.Controller?.Host ?? "the one Windows picked");
        }

        return answered;
    }

    // The read's failure: what was asked of whom, then each attempt's own account in full. The attempt that decided
    // the read is logged by its kind only: the full text goes where a failed read's text always went, to the caller.
    private DirectoryUnavailableException Failure(Read read, Attempt first, Attempt? second, bool secondSaid)
    {
        // Closed first: from here an attempt still running writes nothing, the route it may yet read included.
        read.Close();
        Forget(read.NetBiosDomain);

        var firstDecides = first.Ending != Ending.DidNotAnswer || second is null;
        var unused = firstDecides && second?.Membership is not null;
        if (!firstDecides)
        {
            LogSecond(second!, "the read failed");
        }
        else if (first.Ending == Ending.SessionUnavailable)
        {
            _logger.LogWarning(
                "Membership read: the directory session could not be used ({Shape}); no domain controller was asked for it",
                first.Shape);
        }
        else if (first.Controller is null)
        {
            _logger.LogWarning(
                "Membership read: the read failed with no located domain controller being asked ({Shape})", first.Shape);
        }
        else if (first.Unrecognised)
        {
            _logger.LogWarning(
                "Membership read: domain controller {Controller}, asked for {Purpose}, failed in a way that is not recognised as a domain controller not answering ({Shape}); the failure is taken as its answer, and no other domain controller is asked for it",
                first.Controller.Host, Said(first.Purpose), first.Shape);
        }
        else
        {
            _logger.LogWarning(
                "Membership read: domain controller {Controller} answered for {Purpose} with a failure ({Shape}); a domain controller that answers is not asked again of another",
                first.Controller.Host, Said(first.Purpose), first.Shape);
        }

        var parts = new List<string> { read.Report.Describe(), first.Said };
        if (second is not null && !secondSaid && second.Said.Length > 0)
            parts.Add(second.Said);

        if (unused)
        {
            var other = second!.Controller?.Host ?? "the second domain controller";
            _logger.LogWarning(
                "Membership read: what domain controller {Second} answered is not used; the one asked first is the one believed",
                other);
            parts.Add($"What {other} answered is not used: the domain controller asked first is the one believed.");
        }

        var message = string.Join(" ", parts);
        var cause = (firstDecides ? first : second!).Error;
        return cause is null ? new DirectoryUnavailableException(message) : new DirectoryUnavailableException(message, cause);
    }

    // How a second attempt ended without the account, by its kind only.
    private void LogSecond(Attempt second, string then)
    {
        switch (second.Ending)
        {
            case Ending.DidNotAnswer:
                _logger.LogWarning(
                    "Membership read: domain controller {Controller}, asked second for {Purpose}, did not answer either ({Shape}); {Then}",
                    second.Controller?.Host ?? "the one Windows picked", Said(second.Purpose), second.Shape, then);
                break;
            case Ending.NoOtherController:
                _logger.LogWarning("Membership read: no second domain controller was asked ({Shape}); {Then}", second.Shape, then);
                break;
            case Ending.SessionUnavailable:
                _logger.LogWarning(
                    "Membership read: the second attempt's directory session could not be used ({Shape}); {Then}", second.Shape, then);
                break;
            default:
                _logger.LogWarning(
                    "Membership read: domain controller {Controller}, asked second for {Purpose}, {How} ({Shape}); {Then}",
                    second.Controller?.Host ?? "the one Windows picked", Said(second.Purpose),
                    second.Unrecognised ? "failed in a way that is taken as its answer" : "answered with a failure", second.Shape, then);
                break;
        }
    }

    // What the first attempt was doing when a second controller was sought beside it, and what had answered by then.
    private string SaidOf(Doing doing, MembershipReadReport report)
    {
        var now = doing.Stage switch
        {
            Stage.Asking when doing.Controller is { } controller =>
                $"{controller.Host}, asked for {Said(doing.Purpose)}, had not answered",
            Stage.Asking =>
                $"the domain's own name ({DomainSaid(doing.Request)}), where Windows picks the domain controller, asked for {Said(doing.Purpose)}, had not answered",
            Stage.Locating =>
                $"the locator had not yet named a domain controller of {DomainSaid(doing.Request)}",
            _ => "no domain controller was being asked",
        };

        var answered = report.Asks
            .Where(ask => ask.State == MembershipAskState.Answered)
            .Select(ask => $"{ask.Controller ?? "the domain's own name"} had answered for {Said(ask.Purpose)}")
            .ToList();
        var by = answered.Count == 0 ? string.Empty : $" ({string.Join(" and ", answered)} by then)";
        return $"{SecondControllerAfter.TotalSeconds:0} seconds into the read {now}{by}";
    }

    // One attempt on a worker of its own, under a token of its own: the caller's cancel, or the read ending. The
    // attempt can outlive the read, so its token source is released when its worker ends, and its hold on the read's
    // slot with it.
    private Running Start(Read read, Avoid? avoid, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = source.Token;
        var progress = new Progress();
        Task<Attempt> worker;

        read.Slot.Enter();
        try
        {
            read.Track(source);
            worker = Task.Factory.StartNew(() =>
            {
                try
                {
                    return Try(read, avoid, progress, token);
                }
                finally
                {
                    read.Slot.Leave();
                }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, WorkerScheduler);
        }
        catch
        {
            read.Slot.Leave();
            source.Dispose();
            throw;
        }

        _ = worker.ContinueWith(task =>
        {
            _ = task.Exception;
            source.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return new Running(worker, progress);
    }

    // One attempt, in a command session of its own: where it goes round something, the locator's other controller
    // first; then the route lookups where the domain's mapping is not known yet; then the two reads of the account.
    // Throws only for a cancel of its token; every other end is an Attempt.
    private Attempt Try(Read read, Avoid? avoid, Progress progress, CancellationToken cancellationToken)
    {
        // Why a step is asked by the domain's own name, where one is: the locator's own words, for the read's failure.
        var unlocated = string.Empty;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var commands = OpenSession();
            using var registration = commands.StopWhenCancelled(cancellationToken);

            Controller? other = null;
            if (avoid is not null)
            {
                var replaced = Replace(read, commands, avoid, progress, cancellationToken);
                if (replaced.Ended is { } ended)
                    return ended;

                other = replaced.Controller;
            }

            Controller? route = null;
            if (!read.TryRoute(out var domain) && read.NetBiosDomain is { } netBiosDomain)
            {
                // The route lookups, of a controller of the host's own domain. A mapping learned here is the read's
                // for both its attempts: it is a fact about the forest, not about a controller that fails after it.
                var located = Locate(read, commands, request: null, MembershipAskPurpose.Route, avoid, other, progress, ref unlocated, cancellationToken);
                if (located.Ended is { } ended)
                    return ended;

                route = located.Controller;
                progress.Asking(route, null, MembershipAskPurpose.Route, read.Asking(route?.Host, MembershipAskPurpose.Route, cancellationToken));
                domain = SectionAccessGroupDirectory.ResolveDomainServer(commands, netBiosDomain, cancellationToken, route?.Host);
                read.Learn(domain, cancellationToken);
                Settle(read, progress, MembershipAskState.Answered, cancellationToken);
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
                var located = Locate(read, commands, domain, MembershipAskPurpose.Account, avoid, other, progress, ref unlocated, cancellationToken);
                if (located.Ended is { } ended)
                    return ended;

                account = located.Controller;
            }

            progress.Asking(account, domain, MembershipAskPurpose.Account, read.Asking(account?.Host, MembershipAskPurpose.Account, cancellationToken));
            var membership = ReadAccount(commands, read.UserSid, account?.Host ?? domain, cancellationToken);
            Settle(read, progress, MembershipAskState.Answered, cancellationToken);
            return new Attempt(Ending.Answered, membership, account, MembershipAskPurpose.Account, string.Empty, string.Empty, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            // A command stopped by the cancel can end in an error of its own. That is the cancel, not the directory
            // failing: it must not be counted as a failed read, and nothing is asked again or forgotten for it.
            throw new OperationCanceledException("The membership read was cancelled.", ex, cancellationToken);
        }
        catch (Exception ex)
        {
            return Ended(read, ex, unlocated, progress, cancellationToken);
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

    private static void Settle(Read read, Progress progress, MembershipAskState state, CancellationToken cancellationToken)
    {
        if (progress.Current.Ask is { } ask)
            read.Settle(ask, state, cancellationToken);

        progress.Done();
    }

    // How an attempt that threw ended, read from the failure's structure: the session, a controller that did not
    // answer, a controller's answer, or a failure that is neither by its structure and is taken as the answer.
    private static Attempt Ended(Read read, Exception error, string unlocated, Progress progress, CancellationToken cancellationToken)
    {
        var doing = progress.Current;
        var kind = DirectoryFailure.Read(error);
        var shape = DirectoryFailure.Shape(error);

        if (kind == DirectoryFailureKind.SessionUnavailable)
        {
            return new Attempt(
                Ending.SessionUnavailable, null, null, doing.Purpose,
                $"The directory session could not be used: {Sentence(error.Message)}", shape, error);
        }

        if (doing.Ask is { } ask)
        {
            read.Settle(ask, kind switch
            {
                DirectoryFailureKind.DidNotAnswer => MembershipAskState.DidNotAnswer,
                DirectoryFailureKind.Unrecognised => MembershipAskState.TakenAsAnswer,
                _ => MembershipAskState.AnsweredWithFailure,
            }, cancellationToken);
        }

        var reason = Sentence(error is DirectoryUnavailableException
            ? error.Message
            : $"The directory lookup for the signed-in account failed: {error.Message}");

        if (doing.Ask is null)
        {
            return new Attempt(
                Ending.Failed, null, null, doing.Purpose, $"The read failed while no domain controller was being asked: {reason}", shape, error);
        }

        // By the domain's own name there is no controller to tell apart from another, so the step's failure is the
        // read's, whatever its kind.
        if (doing.Controller is not { } controller)
        {
            return new Attempt(
                Ending.Failed, null, null, doing.Purpose,
                $"{unlocated}Asked by the domain's own name, where Windows picks the domain controller, the read failed: {reason}",
                shape, error);
        }

        return kind switch
        {
            DirectoryFailureKind.DidNotAnswer => new Attempt(
                Ending.DidNotAnswer, null, controller, doing.Purpose, $"{controller.Host} did not answer: {reason}", shape, error),
            DirectoryFailureKind.Unrecognised => new Attempt(
                Ending.Failed, null, controller, doing.Purpose,
                $"{controller.Host} failed in a way that is not recognised as a domain controller not answering ({shape}), so the failure is taken as its answer: {reason}",
                shape, error, Unrecognised: true),
            _ => new Attempt(
                Ending.Failed, null, controller, doing.Purpose, $"{controller.Host} answered: {reason}", shape, error),
        };
    }

    // The controller a second attempt asks in place of what the first was asking, or the attempt's end where there
    // is none. A controller the locator named is gone round by discovering its domain again - forced within the
    // limit, shared with any read that is doing the same - and is never the answer. A domain's own name is gone
    // round by asking the locator again as it was, never forced: it had named no controller to discard.
    private (Controller? Controller, Attempt? Ended) Replace(
        Read read, ISectionAccessDirectoryCommands commands, Avoid avoid, Progress progress, CancellationToken cancellationToken)
    {
        var domainSaid = DomainSaid(avoid.Request);
        progress.Locating(avoid.Request, avoid.Purpose);

        LocatedController answer;
        string asked;
        if (avoid.Host is null)
        {
            answer = DomainControllerLocator.Locate(commands, avoid.Request, rediscover: false, cancellationToken);
            asked = $"The locator, asked again for a domain controller of {domainSaid},";
        }
        else
        {
            var (found, how) = _rediscovery.Rediscover(
                avoid.Key, Clock,
                force =>
                {
                    read.Log(cancellationToken, log =>
                    {
                        if (force)
                        {
                            log.LogInformation(
                                "Membership read: Windows is told to discard the domain controller it remembers for {Domain} and discover another, which affects every program on this server; done at most once in {Seconds:0} seconds for a domain",
                                domainSaid, RediscoveryWindow.TotalSeconds);
                        }
                        else
                        {
                            log.LogInformation(
                                "Membership read: Windows was told to discover another domain controller for {Domain} less than {Seconds:0} seconds ago, so the locator is asked without discarding what it remembers",
                                domainSaid, RediscoveryWindow.TotalSeconds);
                        }
                    });
                    return DomainControllerLocator.Locate(commands, avoid.Request, force, cancellationToken);
                },
                cancellationToken);

            answer = found;
            if (how == Rediscovery.Shared)
            {
                read.Log(cancellationToken, log => log.LogInformation(
                    "Membership read: another read was already having Windows discover another domain controller for {Domain}; what that named is used, and nothing more is discarded",
                    domainSaid));
            }

            asked = how switch
            {
                Rediscovery.Forced => $"The locator, told to discover again for {domainSaid},",
                Rediscovery.Shared => $"The discovery another read had under way for {domainSaid}",
                _ => $"The locator, asked again for {domainSaid} without discarding what it remembers,",
            };
        }

        if (answer.Host is null)
        {
            var why = Sentence(answer.Error ?? "the locator named no domain controller").TrimEnd('.');
            var shape = answer.Cause is { } cause ? DirectoryFailure.Shape(cause) : "no domain controller named";
            if (answer.Cause is { } failed && DirectoryFailure.Read(failed) == DirectoryFailureKind.SessionUnavailable)
            {
                return (null, new Attempt(
                    Ending.SessionUnavailable, null, null, avoid.Purpose, $"The directory session could not be used: {why}.", shape, failed));
            }

            return (null, new Attempt(
                Ending.NoOtherController, null, null, avoid.Purpose,
                $"{asked} named no domain controller ({why}), so no second domain controller was asked.",
                $"the locator named none: {shape}", answer.Cause));
        }

        if (avoid.Host is not null && string.Equals(answer.Host, avoid.Host, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new Attempt(
                Ending.NoOtherController, null, null, avoid.Purpose,
                $"{asked} named {answer.Host} once more, so no second domain controller was asked.",
                $"the locator named {answer.Host} again", null));
        }

        return (new Controller(answer.Host, avoid.Request, answer.Domain), null);
    }

    // The controller one step of an attempt asks: in a second attempt, for what the first was asking, the one that
    // replaced it; otherwise the one the locator names for request (the host's own domain when null), asked as it
    // is, never forced. Where the locator names none the step asks the domain's own name - except in a second
    // attempt, unless the domain is known to be another than that of the controller gone round, where Windows could
    // pick that controller again. A locator that names the controller gone round ends the attempt.
    private (Controller? Controller, Attempt? Ended) Locate(
        Read read, ISectionAccessDirectoryCommands commands, string? request, MembershipAskPurpose purpose, Avoid? avoid,
        Controller? other, Progress progress, ref string unlocated, CancellationToken cancellationToken)
    {
        if (avoid is not null && other is not null && string.Equals(avoid.Request, request, StringComparison.OrdinalIgnoreCase))
            return (other, null);

        var domainSaid = DomainSaid(request);
        progress.Locating(request, purpose);
        var answer = DomainControllerLocator.Locate(commands, request, rediscover: false, cancellationToken);
        if (answer.Host is null)
        {
            var why = Sentence(answer.Error ?? "the locator named no domain controller");
            var shape = answer.Cause is { } cause ? DirectoryFailure.Shape(cause) : "no domain controller named";

            if (answer.Cause is { } failed && DirectoryFailure.Read(failed) == DirectoryFailureKind.SessionUnavailable)
            {
                return (null, new Attempt(
                    Ending.SessionUnavailable, null, null, purpose, $"The directory session could not be used: {why}", shape, failed));
            }

            if (avoid is not null && !avoid.IsOfAnotherDomainThan(request))
            {
                var silent = avoid.Host ?? "the domain's own name";
                return (null, new Attempt(
                    Ending.NoOtherController, null, null, purpose,
                    $"The locator named no domain controller of {domainSaid} ({why.TrimEnd('.')}), and {domainSaid} is not known to be another domain than that of {silent}, which had not answered: its own name, where Windows could pick the same domain controller, was not asked.",
                    $"the locator named none: {shape}", answer.Cause));
            }

            read.Log(cancellationToken, log => log.LogWarning(
                "Membership read: no domain controller of {Domain} could be located ({Shape}), so the domain's own name is asked, where Windows picks the controller",
                domainSaid, shape));
            unlocated += $"No domain controller of {domainSaid} could be located: {why} ";
            return (null, null);
        }

        if (avoid?.Host is { } gone && string.Equals(answer.Host, gone, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new Attempt(
                Ending.NoOtherController, null, null, purpose,
                $"The locator, asked for a domain controller of {domainSaid}, named {answer.Host}, which had not answered, so it was not asked a second time.",
                $"the locator named {answer.Host} again", null));
        }

        return (new Controller(answer.Host, request, answer.Domain), null);
    }

    private static string DomainSaid(string? request) => request ?? "the host's own domain";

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

        // An error that reached here as words alone has no structure to read, so it is carried as what it is: a
        // failure of no recognised kind, not the refusal of something the controller returned.
        if (result.Error is not null)
            throw new DirectoryUnavailableException($"{read} failed: {result.Error}", new InvalidOperationException(result.Error));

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

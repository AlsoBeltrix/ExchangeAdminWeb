using System.Diagnostics;
using System.Security.Claims;
using System.Security.Principal;

namespace ExchangeAdminWeb.Authorization;

/// <summary>The three ways a check of an operator's access can come out.</summary>
public enum AccessCheckOutcome
{
    /// <summary>The directory's answer, within the rule, confirms what the sign-in holds.</summary>
    Confirmed,

    /// <summary>The directory, or the app's own settings, say no.</summary>
    Refused,

    /// <summary>
    /// The check could not be made: no usable answer and none to be had, or a store, a name or the sign-in that cannot be
    /// read. It is never a "no" from the directory, and it changes nothing: the caller refuses what it was asked to do.
    /// </summary>
    Unverified,
}

/// <summary>
/// One answer of the directory about an account: its group SIDs, whether it is enabled, and when the lookup that read it
/// STARTED, on the check's monotonic clock. A class, so "the answer a decision rested on" is this very object.
/// </summary>
public sealed class AccountAnswer
{
    internal AccountAnswer(OperatorDirectoryMembership membership, long started)
    {
        Membership = membership;
        Started = started;
    }

    public OperatorDirectoryMembership Membership { get; }

    /// <summary>When the lookup that read this answer started, as a timestamp of <see cref="OperatorAccessCheck.Clock"/>.</summary>
    public long Started { get; }
}

/// <summary>
/// The account's answer (<see cref="OperatorAccessCheck.AnswerAsync"/>): an answer the rule allows, or none, with why.
/// </summary>
public sealed record AccountAnswerResult(AccountAnswer? Answer, string Detail)
{
    public bool IsUnverified => Answer is null;

    /// <summary>True when the answer came from a lookup this caller waited on, not from the recorded answer.</summary>
    internal bool FromLookup { get; init; }
}

/// <summary>
/// One session comparison (<see cref="OperatorAccessCheck.CheckAsync"/>). <see cref="Detail"/> is for the log and the audit
/// line and names no group.
/// </summary>
public sealed record AccessCheckResult
{
    private static readonly IReadOnlySet<AuthorizationGrant> NoGrants = new HashSet<AuthorizationGrant>();

    private AccessCheckResult(
        AccessCheckOutcome outcome, CircuitRevocationReason? refusalReason, IReadOnlyList<string> removedGroupSids, string detail)
    {
        Outcome = outcome;
        RefusalReason = refusalReason;
        RemovedGroupSids = removedGroupSids;
        Detail = detail;
    }

    public AccessCheckOutcome Outcome { get; }

    /// <summary>Why it was refused: set only when <see cref="Outcome"/> is <see cref="AccessCheckOutcome.Refused"/>.</summary>
    public CircuitRevocationReason? RefusalReason { get; }

    /// <summary>The held SIDs the directory no longer shows, or the SIDs of the grants the app no longer grants.</summary>
    public IReadOnlyList<string> RemovedGroupSids { get; }

    public string Detail { get; }

    /// <summary>On a confirmation, every grant it confirmed: the ones it was given and the ones the sign-in holds now.</summary>
    public IReadOnlySet<AuthorizationGrant> Grants { get; private init; } = NoGrants;

    /// <summary>The directory's answer the outcome rested on; null when it rested on none.</summary>
    public AccountAnswer? Answer { get; private init; }

    /// <summary>
    /// The sign-in holds no group the app grants through. The check passes, but it is not an answer: nothing was read or
    /// recorded, and it is never evidence that the account is enabled.
    /// </summary>
    public bool NothingToConfirm { get; private init; }

    public bool IsConfirmed => Outcome == AccessCheckOutcome.Confirmed;

    /// <summary>
    /// The reason an audit line records: the refusal's own, or <see cref="OperatorAccessCheck.UnverifiedReason"/> - never a
    /// reason that means the directory said no for a check that could not be made.
    /// </summary>
    public string AuditReason => Outcome switch
    {
        AccessCheckOutcome.Refused => RefusalReason!.Value.ToString(),
        AccessCheckOutcome.Unverified => OperatorAccessCheck.UnverifiedReason,
        _ => nameof(AccessCheckOutcome.Confirmed),
    };

    internal static AccessCheckResult Confirmed(string detail, IReadOnlySet<AuthorizationGrant> grants, AccountAnswer answer) =>
        new(AccessCheckOutcome.Confirmed, null, Array.Empty<string>(), detail) { Grants = grants, Answer = answer };

    internal static AccessCheckResult NothingHeld(string detail) =>
        new(AccessCheckOutcome.Confirmed, null, Array.Empty<string>(), detail) { NothingToConfirm = true };

    internal static AccessCheckResult Refused(
        CircuitRevocationReason reason, IReadOnlyList<string> removedGroupSids, string detail, AccountAnswer? answer) =>
        new(AccessCheckOutcome.Refused, reason, removedGroupSids, detail) { Answer = answer };

    public static AccessCheckResult Unverified(string detail) =>
        new(AccessCheckOutcome.Unverified, null, Array.Empty<string>(), detail);
}

/// <summary>
/// The one rule for when the directory is asked about an operator, and the session comparison made on its answer.
/// </summary>
/// <remarks>
/// <para>
/// The rule: an answer about an account - its group membership and whether it is enabled - may be used while less than
/// <see cref="CircuitRevalidationOptions.Interval"/> has passed since the lookup that read it STARTED, on the monotonic
/// clock. A decision with no usable answer looks the account up first. When the lookup fails the decision is
/// <see cref="AccessCheckOutcome.Unverified"/>, and nothing else changes: the account's recorded answer stays as it was
/// and ages out on its own. There is no timer, no older answer to fall back to and no count of failures.
/// </para>
/// <para>
/// Per account SID this holds, in memory, two things: the account's recorded answer and the lookup under way for it, if
/// any. At most one lookup runs per account; everyone who needs the answer meanwhile waits for it and takes its outcome,
/// failure included, and none of them starts another. A lookup runs under its own token, cancelled
/// <see cref="CircuitRevalidationOptions.LookupTimeout"/> after it is created - time queued for a worker included - and
/// linked to no caller's token, and ends at that bound whether or not the directory stops; an answer that comes after it
/// is not used. Only a lookup that returned an answer writes, stamped with its start. An
/// answer already older than the interval when it arrives is recorded and is not usable. One lock guards the store, and
/// nothing is awaited inside it. Answers the rule no longer allows are swept when an answer is recorded.
/// </para>
/// <para>
/// While the circuit keeps its own check and recorded answers, the two share every answer either reads
/// (<see cref="Record"/>, <see cref="AnswerRecorded"/>): for one account the answer read last, by either, is the one
/// both decide on, so a newer refusal is never outvoted by an older confirmation. A failed read on either changes
/// neither.
/// </para>
/// <para>
/// A caller waits at most <see cref="CircuitRevalidationOptions.LookupTimeout"/> from its own arrival. A caller whose wait
/// runs out gets Unverified, saying which domain controllers the lookup had asked; one whose token is cancelled gets its
/// own cancellation. Neither changes anything. Everything else - an unexpected exception included - is a result.
/// </para>
/// <para>
/// The session comparison: the consulted groups the sign-in holds, and the grants a session was already confirmed through,
/// compared by SID with the directory's <c>tokenGroups</c>, and the account's enabled flag (aud-a29b, aud-a29d). A page
/// request alone reads again when a recorded answer would refuse it, so access given back works at the next reload.
/// </para>
/// </remarks>
public sealed class OperatorAccessCheck
{
    /// <summary>The audit reason of a check that could not be made.</summary>
    public const string UnverifiedReason = "Unverified";

    private static readonly IReadOnlySet<AuthorizationGrant> NothingCaptured = new HashSet<AuthorizationGrant>();

    private readonly IOperatorMembershipDirectory _directory;
    private readonly AuthorizationGroupInventory _inventory;
    private readonly CircuitRevalidationOptions _options;
    private readonly ILogger _logger;

    private readonly object _sync = new();
    private readonly Dictionary<string, AccountState> _accounts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many session comparisons may prepare (read the grant inventory, translate names) at once.</summary>
    internal const int PreparationSlots = 2;

    private readonly SemaphoreSlim _preparations = new(PreparationSlots, PreparationSlots);

    /// <summary>The preparations holding a slot right now, for a test.</summary>
    internal int PreparationsUnderWay => PreparationSlots - _preparations.CurrentCount;

    public OperatorAccessCheck(
        IOperatorMembershipDirectory directory,
        AuthorizationGroupInventory inventory,
        CircuitRevalidationOptions options,
        ILogger<OperatorAccessCheck>? logger = null)
    {
        _directory = directory;
        _inventory = inventory;
        _options = options;
        _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    /// <summary>
    /// The monotonic clock an answer's age is measured on. A test sets its own; nothing else does. The bounds on a lookup
    /// and on a caller's wait are real time.
    /// </summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Awaited as a lookup's worker starts, before its read: a test holds the worker with it; nothing else sets it.</summary>
    internal Func<Task>? BeforeRead { get; init; }

    /// <summary>Awaited before a page request reads a recorded refusal again: a test holds one with it; nothing else sets it.</summary>
    internal Func<Task>? BeforeReread { get; init; }

    /// <summary>Run with who asked when a caller takes a lookup it did not start: a test's signal; nothing else sets it.</summary>
    internal Action<string>? JoinedALookup { get; init; }

    /// <summary>
    /// The account's answer: the recorded one if the rule allows it - returned at once, with no lookup and no thread hop -
    /// otherwise the outcome of the account's lookup, the one under way or a new one.
    /// </summary>
    /// <param name="askedBy">Who needs the answer, for the line a new lookup logs.</param>
    /// <exception cref="OperationCanceledException">Only for <paramref name="cancellationToken"/>.</exception>
    public Task<AccountAnswerResult> AnswerAsync(
        string userSid, string? accountName, string askedBy, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        cancellationToken.ThrowIfCancellationRequested();

        if (UsableAnswerFor(userSid) is { } usable)
            return Task.FromResult(new AccountAnswerResult(usable, "The account's recorded answer."));

        return WaitBoundedAsync(userSid, accountName, askedBy, cancellationToken);
    }

    private async Task<AccountAnswerResult> WaitBoundedAsync(
        string userSid, string? accountName, string askedBy, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(_options.LookupTimeout);
        return await AnswerCoreAsync(userSid, accountName, askedBy, lookUpEvenIfUsable: false, progress: null, wait.Token, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The session comparison for a sign-in and the grants its session was already confirmed through: Confirmed, Refused
    /// (<see cref="CircuitRevocationReason.MembershipChanged"/>, <see cref="CircuitRevocationReason.AccountDisabled"/> or
    /// <see cref="CircuitRevocationReason.GrantRemoved"/>) or Unverified.
    /// </summary>
    /// <exception cref="OperationCanceledException">Only for <paramref name="cancellationToken"/>.</exception>
    public Task<AccessCheckResult> CheckAsync(
        ClaimsPrincipal user, IReadOnlySet<AuthorizationGrant> captured, string askedBy, CancellationToken cancellationToken)
        => RunCheckAsync(user, captured, askedBy, rereadARefusal: false, policyGroups: null, cancellationToken);

    /// <summary>
    /// The comparison a policy of a static group list is decided on: nothing captured, and a confirmation only where the
    /// directory's answer also shows the account in one of <paramref name="policyGroups"/> - that policy's own list, its
    /// names translated as the inventory translates them. Otherwise Refused; or Unverified where a group of the list is known
    /// only by a name that cannot be translated, which confirms nothing.
    /// </summary>
    /// <exception cref="OperationCanceledException">Only for <paramref name="cancellationToken"/>.</exception>
    public Task<AccessCheckResult> CheckPolicyAsync(
        ClaimsPrincipal user, IReadOnlyList<string> policyGroups, string askedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policyGroups);
        return RunCheckAsync(user, NothingCaptured, askedBy, rereadARefusal: false, policyGroups, cancellationToken);
    }

    /// <summary>
    /// For a grant decided outside the policies (a module admin's): whether the account's answer - the recorded one if the
    /// rule allows it, otherwise its lookup - shows the account enabled and in one of <paramref name="groupSids"/>. Confirmed
    /// or Refused on the answer; Unverified when the sign-in's account cannot be read or no answer can be had.
    /// </summary>
    /// <exception cref="OperationCanceledException">Only for <paramref name="cancellationToken"/>.</exception>
    public async Task<AccessCheckOutcome> ConfirmsOneOfAsync(
        ClaimsPrincipal user, IReadOnlyCollection<string> groupSids, string askedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(groupSids);

        var userSid = AccountSidOf(user);
        if (!IsAccountSid(userSid))
            return AccessCheckOutcome.Unverified;

        AccountAnswerResult result;
        try
        {
            result = await AnswerAsync(userSid!, user.Identity?.Name, askedBy, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return AccessCheckOutcome.Unverified;
        }

        if (result.Answer is not { } answer)
            return AccessCheckOutcome.Unverified;

        if (!answer.Membership.AccountEnabled)
            return AccessCheckOutcome.Refused;

        var current = new HashSet<string>(answer.Membership.GroupSids, StringComparer.OrdinalIgnoreCase);
        return groupSids.Any(current.Contains) ? AccessCheckOutcome.Confirmed : AccessCheckOutcome.Refused;
    }

    /// <summary>
    /// The comparison a page request makes before its page is rendered: nothing captured, and a recorded answer that would
    /// refuse is read again, so the refusal is always the directory's current word.
    /// </summary>
    /// <exception cref="OperationCanceledException">Only for <paramref name="cancellationToken"/>.</exception>
    public Task<AccessCheckResult> CheckPageRequestAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
        => RunCheckAsync(user, NothingCaptured, PageRequestAsker, rereadARefusal: true, policyGroups: null, cancellationToken);

    internal const string PageRequestAsker = "PageRequest";

    private async Task<AccessCheckResult> RunCheckAsync(
        ClaimsPrincipal user, IReadOnlySet<AuthorizationGrant> captured, string askedBy, bool rereadARefusal,
        IReadOnlyList<string>? policyGroups, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(captured);
        cancellationToken.ThrowIfCancellationRequested();

        // The caller's own bound, from its arrival. It ends this caller's wait, never the lookup.
        var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(_options.LookupTimeout);
        var progress = new CheckProgress();

        // Off the caller's thread: the inventory reads SQLite and may translate names through LSA, which can block. The
        // wait's token source is released when the check ends, which can be after this method returns.
        var check = Task.Run(
            () => CheckCoreAsync(user, captured, askedBy, rereadARefusal, policyGroups, progress, wait.Token, cancellationToken),
            CancellationToken.None);
        _ = check.ContinueWith(task =>
        {
            _ = task.Exception;
            wait.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            return await check.WaitAsync(_options.LookupTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (TimeoutException)
        {
            // The caller is answered now, so its check admits no lookup from here, whichever timer fired first.
            try
            {
                wait.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The check has ended meanwhile.
            }

            return AccessCheckResult.Unverified(progress.Waiting is { } waiting ? TimedOut(waiting.Report) : PreparationTimedOut());
        }
        catch (Exception ex)
        {
            return AccessCheckResult.Unverified($"The access check could not be completed: {ex.Message}");
        }
    }

    private async Task<AccessCheckResult> CheckCoreAsync(
        ClaimsPrincipal user, IReadOnlySet<AuthorizationGrant> captured, string askedBy, bool rereadARefusal,
        IReadOnlyList<string>? policyGroups, CheckProgress progress, CancellationToken wait, CancellationToken cancellationToken)
    {
        SessionToCompare session;
        PolicyGroups? policy = null;

        // At most PreparationSlots preparations at a time: each reads the stores and may translate names synchronously,
        // which a stalled name lookup holds. A check that gets no slot before its own bound is Unverified at it, and is
        // never prepared afterwards; nothing waits on a thread for a slot.
        try
        {
            await _preparations.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AccessCheckResult.Unverified(PreparationTimedOut());
        }

        try
        {
            var prepared = Prepare(user, captured, _inventory);
            switch (prepared)
            {
                case SessionPreparation.CannotBeMade cannot:
                    return AccessCheckResult.Unverified(cannot.Detail);
                case SessionPreparation.Withdrawn withdrawn:
                    return AccessCheckResult.Refused(CircuitRevocationReason.GrantRemoved, withdrawn.Sids, withdrawn.Detail, answer: null);
                case SessionPreparation.NothingHeld nothing:
                    return AccessCheckResult.NothingHeld(nothing.Detail);
                default:
                    session = ((SessionPreparation.Compare)prepared).Session;
                    break;
            }

            if (policyGroups is not null)
                policy = ResolvePolicyGroups(policyGroups);
        }
        catch (Exception ex)
        {
            // An unreadable store or a name that cannot be translated is never "nothing granted".
            return AccessCheckResult.Unverified($"The access check could not be completed: {ex.Message}");
        }
        finally
        {
            _preparations.Release();
        }

        try
        {
            var answer = await AnswerCoreAsync(
                    session.UserSid, session.AccountName, askedBy, lookUpEvenIfUsable: false, progress, wait, cancellationToken)
                .ConfigureAwait(false);
            if (answer.Answer is null)
                return AccessCheckResult.Unverified(answer.Detail);

            var verdict = CompareTo(answer.Answer, session);

            // A page request is never refused by a recorded answer: one that would refuse is read again.
            if (rereadARefusal && verdict.Outcome == AccessCheckOutcome.Refused && !answer.FromLookup)
            {
                if (BeforeReread is { } beforeReread)
                    await beforeReread().ConfigureAwait(false);

                // The lookup that was under way when the recorded answer was taken is the re-read, even if it has ended.
                answer = await AnswerCoreAsync(
                        session.UserSid, session.AccountName, askedBy, lookUpEvenIfUsable: true, progress, wait, cancellationToken,
                        join: progress.UnderWayWithTheRecordedAnswer)
                    .ConfigureAwait(false);
                if (answer.Answer is null)
                    return AccessCheckResult.Unverified(answer.Detail);

                verdict = CompareTo(answer.Answer, session);
            }

            return policy is not null && verdict.IsConfirmed ? ConfirmedForThePolicy(verdict, policy) : verdict;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AccessCheckResult.Unverified($"The access check could not be completed: {ex.Message}");
        }
    }

    private static AccessCheckResult CompareTo(AccountAnswer answer, SessionToCompare session)
    {
        var (reason, removed, detail) = Compare(answer.Membership, session.Held);
        return reason is { } refused
            ? AccessCheckResult.Refused(refused, removed, detail, answer)
            : AccessCheckResult.Confirmed(detail, session.Confirmed, answer);
    }

    // A policy's own groups as SIDs, and whether any of them is known only by a name that could not be translated.
    private sealed record PolicyGroups(IReadOnlyList<string> Sids, bool SomeUntranslated);

    private PolicyGroups ResolvePolicyGroups(IReadOnlyList<string> groups)
    {
        var sids = new List<string>();
        var untranslated = false;
        foreach (var group in groups)
        {
            if (string.IsNullOrWhiteSpace(group))
                continue;

            if (_inventory.SidOfStaticGroup(group) is { } sid)
                sids.Add(sid);
            else
                untranslated = true;
        }

        return new PolicyGroups(sids, untranslated);
    }

    // A confirmation of the session is a confirmation of the policy only where the directory's answer shows the account in one
    // of the policy's own groups: any other group the sign-in holds says nothing of this policy.
    private static AccessCheckResult ConfirmedForThePolicy(AccessCheckResult confirmed, PolicyGroups policy)
    {
        var current = new HashSet<string>(confirmed.Answer!.Membership.GroupSids, StringComparer.OrdinalIgnoreCase);
        if (policy.Sids.Any(current.Contains))
            return confirmed;

        if (policy.SomeUntranslated)
        {
            return AccessCheckResult.Unverified(
                "A group this access is configured through is known only by a name that could not be translated to a SID, "
                + "so the directory cannot confirm it.");
        }

        return AccessCheckResult.Refused(
            CircuitRevocationReason.MembershipChanged,
            policy.Sids.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(sid => sid, StringComparer.OrdinalIgnoreCase).ToList(),
            "The account is in none of the groups this access is configured through.",
            confirmed.Answer);
    }

    // The account's answer, or its lookup's outcome. Waits for a lookup with the caller's wait token; never cancels it.
    private async Task<AccountAnswerResult> AnswerCoreAsync(
        string userSid, string? accountName, string askedBy, bool lookUpEvenIfUsable, CheckProgress? progress,
        CancellationToken wait, CancellationToken cancellationToken, Lookup? join = null)
    {
        Lookup lookup;
        var started = false;
        while (true)
        {
            Lookup? held = null;
            lock (_sync)
            {
                if (!_accounts.TryGetValue(userSid, out var account))
                    _accounts[userSid] = account = new AccountState();

                if (join is null && !lookUpEvenIfUsable && account.Answer is { } recorded && IsUsable(recorded))
                {
                    // Taken together with the recorded answer, so a re-read of it shares this lookup.
                    if (progress is not null)
                        progress.UnderWayWithTheRecordedAnswer = account.Lookup;
                    return new AccountAnswerResult(recorded, "The account's recorded answer.");
                }

                if (join is not null)
                {
                    lookup = join;
                }
                else if (account.Lookup is { Ended: true } abandoned)
                {
                    held = abandoned;
                    lookup = abandoned;
                }
                else if (account.Lookup is { } underWay)
                {
                    lookup = underWay;
                }
                else if (wait.IsCancellationRequested)
                {
                    // The caller has gone, or its bound ran out before it got here: no lookup is started on its behalf.
                    if (account.Answer is null)
                        _accounts.Remove(userSid);

                    cancellationToken.ThrowIfCancellationRequested();
                    return new AccountAnswerResult(null, PreparationTimedOut());
                }
                else
                {
                    var created = new Lookup(Clock.GetTimestamp());
                    lookup = created;
                    account.Lookup = created;
                    // Never run inline: the lookup takes this lock when it ends.
                    created.Outcome = Task.Run(() => RunLookupAsync(userSid, accountName, created), CancellationToken.None);
                    started = true;
                }

                // Under the lock, so a check whose own bound runs out from here says it was waiting on the directory.
                if (progress is not null)
                    progress.Waiting = lookup;
            }

            if (held is null)
                break;

            // The account's last lookup has ended and its read has not returned: no other read is started until it does.
            try
            {
                await held.Released.Task.WaitAsync(wait).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new AccountAnswerResult(
                    null,
                    "The account's last directory lookup has not returned, so no other was started. " + TimedOut(held.Report))
                { FromLookup = true };
            }
        }

        if (started)
        {
            _logger.LogInformation(
                "Directory lookup started for {Account} ({AskedBy})", string.IsNullOrWhiteSpace(accountName) ? userSid : accountName, askedBy);
        }
        else
        {
            JoinedALookup?.Invoke(askedBy);
        }

        LookupOutcome outcome;
        try
        {
            outcome = await lookup.Outcome!.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AccountAnswerResult(null, TimedOut(lookup.Report)) { FromLookup = true };
        }

        if (outcome.Answer is not { } answer)
            return new AccountAnswerResult(null, outcome.Detail) { FromLookup = true };

        if (!IsUsable(answer))
        {
            return new AccountAnswerResult(
                null,
                $"The directory answered {Clock.GetElapsedTime(answer.Started).TotalSeconds:0} seconds after its lookup started, "
                + $"longer than the {_options.Interval.TotalSeconds:0} seconds an answer may be used.")
            { FromLookup = true };
        }

        return new AccountAnswerResult(answer, outcome.Detail) { FromLookup = true };
    }

    // One lookup, under its own token and bound. Ends at its bound whether or not the directory stops; only an answer writes.
    private async Task<LookupOutcome> RunLookupAsync(string userSid, string? accountName, Lookup lookup)
    {
        if (BeforeRead is { } beforeRead)
            await beforeRead().ConfigureAwait(false);

        // The lookup's one bound, from its creation: the reader is given what is left of it, and nothing when nothing is.
        var remaining = _options.LookupTimeout - Stopwatch.GetElapsedTime(lookup.Created);
        var token = new CancellationTokenSource();
        if (remaining > TimeSpan.Zero)
            token.CancelAfter(remaining);

        LookupOutcome outcome;
        Task<OperatorDirectoryMembership>? read = null;
        try
        {
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException();

            var netBiosDomain = SectionAccessDirectoryReading.NetBiosFromNTAccount(accountName);
            read = Task.Run(
                () => _directory is IReportingOperatorMembershipDirectory reporting
                    ? reporting.GetMembershipAsync(userSid, netBiosDomain, lookup.Report, token.Token)
                    : _directory.GetMembershipAsync(userSid, netBiosDomain, token.Token),
                CancellationToken.None);

            // The token is released when the read itself ends, which may be after this lookup has ended at its bound; the
            // account's reservation with it.
            _ = read.ContinueWith(task =>
            {
                _ = task.Exception;
                token.Dispose();
                lock (_sync)
                {
                    if (lookup.Ended)
                        ReleaseLocked(userSid, lookup);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            var membership = await read.WaitAsync(remaining).ConfigureAwait(false);
            // The clock is read again before the answer is published: one that came after the bound is not used.
            outcome = membership?.GroupSids is null
                ? LookupOutcome.Failed("The directory lookup returned no answer.")
                : Stopwatch.GetElapsedTime(lookup.Created) >= _options.LookupTimeout
                    ? LookupOutcome.Failed(TimedOut(lookup.Report))
                    : LookupOutcome.Answered(new AccountAnswer(membership, lookup.Started));
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            outcome = LookupOutcome.Failed(TimedOut(lookup.Report));
        }
        catch (Exception ex)
        {
            outcome = LookupOutcome.Failed($"The directory lookup failed: {ex.Message}");
        }

        if (read is null)
            token.Dispose();

        var recorded = false;
        lock (_sync)
        {
            if (!_accounts.TryGetValue(userSid, out var account))
                _accounts[userSid] = account = new AccountState();

            if (outcome.Answer is { } answer)
            {
                if (account.Answer is null || account.Answer.Started <= answer.Started)
                {
                    account.Answer = answer;
                    recorded = true;
                }
                else
                {
                    // A newer answer was recorded while this lookup ran - another path read the account later. It is the one
                    // this lookup's waiters decide on, as everyone else does: an older answer is never handed on over it.
                    outcome = LookupOutcome.Superseded(account.Answer);
                }
            }

            // A read still running keeps its directory slot, and the account keeps this lookup until it returns: a read
            // that ignores its cancellation is never joined by a second for the same account.
            lookup.Ended = true;
            if (read is null || read.IsCompleted)
                ReleaseLocked(userSid, lookup);

            if (outcome.Answer is not null)
                SweepLocked(userSid);
        }

        if (recorded)
            AnswerRecorded?.Invoke(userSid, outcome.Answer!);

        if (outcome.Answer is null)
        {
            _logger.LogWarning(
                "The directory lookup for {Account} failed: {Failure}", string.IsNullOrWhiteSpace(accountName) ? userSid : accountName, outcome.Detail);
        }

        return outcome;
    }

    /// <summary>
    /// Raised, outside the lock, with every answer a lookup of this check records, so the circuit's own recorded answers
    /// decide on it too while they exist. A failed lookup raises nothing.
    /// </summary>
    internal event Action<string, AccountAnswer>? AnswerRecorded;

    /// <summary>
    /// Records an answer the circuit's own check read, stamped with its read's start on <see cref="Clock"/>, unless the
    /// account's recorded answer is newer: whichever path read the directory last, its answer is the one both decide on.
    /// Raises nothing.
    /// </summary>
    internal void Record(string userSid, OperatorDirectoryMembership membership, long started)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        ArgumentNullException.ThrowIfNull(membership);

        lock (_sync)
        {
            if (!_accounts.TryGetValue(userSid, out var account))
                _accounts[userSid] = account = new AccountState();

            if (account.Answer is null || account.Answer.Started <= started)
                account.Answer = new AccountAnswer(membership, started);

            SweepLocked(userSid);
        }
    }

    /// <summary>True while the account's lookup has ended and its directory read has not returned, for a test.</summary>
    internal bool LookupEndedAndReadHeldFor(string userSid)
    {
        lock (_sync)
            return _accounts.TryGetValue(userSid, out var account) && account.Lookup is { Ended: true };
    }

    /// <summary>Every recorded answer right now, usable or not, for the circuit's check to start from.</summary>
    internal IReadOnlyList<(string UserSid, AccountAnswer Answer)> RecordedAnswers()
    {
        lock (_sync)
            return _accounts.Where(entry => entry.Value.Answer is not null).Select(entry => (entry.Key, entry.Value.Answer!)).ToList();
    }

    // The lookup and its read have both ended: the account is free for another. Once per lookup.
    private void ReleaseLocked(string userSid, Lookup lookup)
    {
        if (lookup.ReadEnded)
            return;

        lookup.ReadEnded = true;
        if (_accounts.TryGetValue(userSid, out var account) && ReferenceEquals(account.Lookup, lookup))
        {
            account.Lookup = null;
            if (account.Answer is null)
                _accounts.Remove(userSid);
        }

        lookup.Released.TrySetResult();
    }

    // Every other account whose answer the rule no longer allows and whose lookup is not under way (aud-a29j's rule).
    private void SweepLocked(string recorded)
    {
        List<string>? expired = null;
        foreach (var (sid, account) in _accounts)
        {
            if (string.Equals(sid, recorded, StringComparison.OrdinalIgnoreCase) || account.Lookup is not null)
                continue;

            if (account.Answer is null || !IsUsable(account.Answer))
                (expired ??= new List<string>()).Add(sid);
        }

        foreach (var sid in expired ?? Enumerable.Empty<string>())
            _accounts.Remove(sid);
    }

    private bool IsUsable(AccountAnswer answer) => Clock.GetElapsedTime(answer.Started) < _options.Interval;

    /// <summary>The account's recorded answer if the rule allows it, else null. No lookup.</summary>
    public AccountAnswer? UsableAnswerFor(string userSid)
    {
        lock (_sync)
            return _accounts.TryGetValue(userSid, out var account) && account.Answer is { } answer && IsUsable(answer) ? answer : null;
    }

    /// <summary>The account's recorded answer, usable or not, for a test to see what is kept.</summary>
    internal AccountAnswer? RecordedAnswerFor(string userSid)
    {
        lock (_sync)
            return _accounts.TryGetValue(userSid, out var account) ? account.Answer : null;
    }

    /// <summary>The account SIDs with an answer recorded right now, for a test.</summary>
    internal IReadOnlyCollection<string> RecordedAccountSids
    {
        get
        {
            lock (_sync)
                return _accounts.Where(entry => entry.Value.Answer is not null).Select(entry => entry.Key).ToArray();
        }
    }

    private string PreparationTimedOut() =>
        $"The access check's preparation (the access settings and the configured group names) did not finish within {_options.LookupTimeout.TotalSeconds:0} seconds, so the directory was not asked.";

    private string TimedOut(MembershipReadReport? report)
    {
        var detail = $"The directory did not answer within {_options.LookupTimeout.TotalSeconds:0} seconds.";
        return report is { Begun: true } ? $"{detail} {report.Describe()}" : detail;
    }

    // ------------------------------------------------------------------ the comparison, shared with the circuit's check

    /// <summary>What a session comparison compares, once the sign-in and the app's settings have been read.</summary>
    internal sealed record SessionToCompare(
        string UserSid, string? AccountName, IReadOnlyList<string> Held, IReadOnlySet<AuthorizationGrant> Confirmed);

    /// <summary>The sign-in and the settings read, before the directory is asked.</summary>
    internal abstract record SessionPreparation
    {
        private SessionPreparation()
        {
        }

        /// <summary>No usable account SID, or a static grant the directory cannot attest to.</summary>
        public sealed record CannotBeMade(string Detail) : SessionPreparation;

        /// <summary>A captured grant the app no longer grants: refused without a lookup.</summary>
        public sealed record Withdrawn(IReadOnlyList<string> Sids, string Detail) : SessionPreparation;

        /// <summary>The sign-in holds no group the app grants through.</summary>
        public sealed record NothingHeld(string Detail) : SessionPreparation;

        public sealed record Compare(SessionToCompare Session) : SessionPreparation;
    }

    /// <summary>
    /// Steps 1 to 5 of a session comparison: the account SID, the grant inventory, a withdrawn grant, a static grant the
    /// directory cannot attest to, and the held SIDs.
    /// </summary>
    /// <exception cref="InvalidOperationException">A grant store could not be read.</exception>
    /// <exception cref="DirectoryUnavailableException">A configured group name could not be translated.</exception>
    internal static SessionPreparation Prepare(
        ClaimsPrincipal user, IReadOnlySet<AuthorizationGrant> captured, AuthorizationGroupInventory inventoryReader)
    {
        var userSid = AccountSidOf(user);
        var accountName = user.Identity?.Name;
        if (!IsAccountSid(userSid))
        {
            return new SessionPreparation.CannotBeMade(
                "The signed-in principal carries no usable account SID, or its name, account and groups are not one identity's, so its access cannot be re-checked.");
        }

        var inventory = inventoryReader.Read();

        // A grant this session came through that the app no longer grants. The page it opened may never ask again, so the
        // removal itself refuses; the directory has nothing to add.
        var withdrawn = captured.Where(grant => !inventory.Grants.Contains(grant)).ToList();
        if (withdrawn.Count > 0)
        {
            return new SessionPreparation.Withdrawn(
                withdrawn
                    .Select(grant => grant.Sid)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(sid => sid, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                $"{withdrawn.Count} grant(s) this session's access came through no longer exist in the app's access settings.");
        }

        // What is compared: the grants already captured, plus every grant the sign-in holds now. The captured ones stay in
        // even when this sign-in no longer carries their group - a reconnect's token is not evidence they stopped being used.
        var tokenGroups = new HashSet<string>(GroupMembershipChecker.ExtractGroupClaims(user), StringComparer.OrdinalIgnoreCase);

        // A static grant the directory cannot attest to (aud-a29e) fails closed. The detail names the setting, never the group.
        var unconfirmable = inventory.Unrevalidatable
            .Where(grant => tokenGroups.Contains(grant.Sid))
            .Select(grant => grant.Source)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(source => source, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unconfirmable.Count > 0)
        {
            return new SessionPreparation.CannotBeMade(
                "This session's access may come through a configured group that cannot be re-checked "
                + $"against the directory ({string.Join(", ", unconfirmable)}).");
        }

        var confirmed = new HashSet<AuthorizationGrant>(captured);
        confirmed.UnionWith(inventory.Grants.Where(grant => tokenGroups.Contains(grant.Sid)));
        var held = confirmed
            .Select(grant => grant.Sid)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(sid => sid, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (held.Count == 0)
            return new SessionPreparation.NothingHeld("The principal holds no group an authorization gate consults.");

        return new SessionPreparation.Compare(new SessionToCompare(userSid!, accountName, held, confirmed));
    }

    /// <summary>Step 7: disabled refuses; a held SID missing refuses; otherwise confirmed. Null reason confirms.</summary>
    internal static (CircuitRevocationReason? Reason, IReadOnlyList<string> Removed, string Detail) Compare(
        OperatorDirectoryMembership membership, IReadOnlyList<string> held)
    {
        // A disabled account keeps its group memberships, and disabling is the usual way someone leaves.
        if (!membership.AccountEnabled)
            return (CircuitRevocationReason.AccountDisabled, Array.Empty<string>(), "The account is disabled in the directory.");

        var current = new HashSet<string>(membership.GroupSids, StringComparer.OrdinalIgnoreCase);
        var removed = held.Where(sid => !current.Contains(sid)).ToList();
        if (removed.Count > 0)
        {
            return (
                CircuitRevocationReason.MembershipChanged,
                removed,
                $"The account is no longer in {removed.Count} group(s) this session's access was granted through.");
        }

        return (null, Array.Empty<string>(), $"The account still holds all {held.Count} consulted group(s).");
    }

    /// <summary>
    /// The primary SID of the one identity <see cref="ClaimsPrincipal.Identity"/> is - the identity the name is read from -
    /// when the principal's account and groups can be said to come from it alone. Null when that identity carries no primary
    /// SID or two different ones, or when another identity of the principal carries a primary SID or a group claim: a
    /// decision would then rest on one identity's name and another's account or groups. The app's own sign-in gives a
    /// principal one identity; this is the fail-closed answer for any other shape.
    /// </summary>
    internal static string? AccountSidOf(ClaimsPrincipal user)
    {
        if (user.Identity is not ClaimsIdentity named)
            return null;

        string? sid = null;
        foreach (var claim in named.FindAll(ClaimTypes.PrimarySid))
        {
            if (sid is not null && !string.Equals(sid, claim.Value, StringComparison.OrdinalIgnoreCase))
                return null;
            sid = claim.Value;
        }

        foreach (var other in user.Identities)
        {
            if (ReferenceEquals(other, named))
                continue;

            if (other.Claims.Any(claim =>
                    string.Equals(claim.Type, ClaimTypes.PrimarySid, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, other.RoleClaimType, StringComparison.OrdinalIgnoreCase)
                    || GroupMembershipChecker.GroupClaimTypes.Contains(claim.Type, StringComparer.OrdinalIgnoreCase)))
            {
                return null;
            }
        }

        return sid;
    }

    internal static bool IsAccountSid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        try
        {
            return new SecurityIdentifier(value).IsAccountSid();
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ the store

    private sealed class AccountState
    {
        public AccountAnswer? Answer;
        public Lookup? Lookup;
    }

    private sealed class Lookup(long started)
    {
        public long Started { get; } = started;

        // When it was created, in real time: its one bound of LookupTimeout runs from here, queueing included.
        public long Created { get; } = Stopwatch.GetTimestamp();

        // Set under the lock before anyone else can see this lookup.
        public Task<LookupOutcome>? Outcome;

        // How far the directory read has got, kept current by a directory that reports it.
        public MembershipReadReport Report { get; } = new();

        // Set under the lock. Ended: the lookup has its outcome. ReadEnded: its directory read has returned too, and with
        // it the directory's slot; until then the lookup stays the account's, so no other read is started for it.
        public bool Ended;
        public bool ReadEnded;

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record LookupOutcome(AccountAnswer? Answer, string Detail)
    {
        public static LookupOutcome Answered(AccountAnswer answer) => new(answer, "The directory answered.");

        public static LookupOutcome Superseded(AccountAnswer newer) =>
            new(newer, "The directory answered; a newer answer for the account, read meanwhile, decides.");

        public static LookupOutcome Failed(string detail) => new(null, detail);
    }

    // Which lookup a check is waiting on, so a check whose own bound runs out can say how far that lookup had got.
    private sealed class CheckProgress
    {
        public volatile Lookup? Waiting;

        // The account's lookup under way when the check took its recorded answer, if any.
        public volatile Lookup? UnderWayWithTheRecordedAnswer;
    }
}

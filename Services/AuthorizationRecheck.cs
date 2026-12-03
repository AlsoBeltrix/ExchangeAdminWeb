using System.Collections.Immutable;
using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// The authorization re-check a write makes immediately before it is sent: everything the write was allowed on, asked
/// again, afresh, as one call. A page states what its write is allowed on as a <see cref="WritePermission"/>; once the
/// write's target has been put through the protected-principal check that becomes a <see cref="WriteAuthority"/>, which
/// the service that sends the write asks as its last step, and sends through: <see cref="SendAsync{T}"/>,
/// <see cref="SendOnPoolAsync{T}"/>, or for a pooled Exchange connection <see cref="CommandRecheck"/>. Each reads the
/// circuit's revocation mark once more, synchronously, immediately before the write is issued.
/// </summary>
/// <remarks>
/// Every ask is bounded and fail closed: one that is missing, throws or does not answer within <see cref="Bound"/>
/// refuses, and none is ever read as "still authorized". An ask decides from the operator's token and from reads of
/// the stores, all of which answer synchronously, so it is started on the thread pool: run inline, one that blocks
/// would hand back no task for the bound to apply to. An ask only reads - the authentication state, the authorization
/// service, the section-access store - and its answer is taken by the caller that waited for it, so one abandoned at
/// the bound ends on its own, late, and changes nothing. None of what it reads belongs to the circuit's dispatcher:
/// the authentication state is a task the provider holds and hands back as it is, and the authorization handler is a
/// singleton over singleton stores.
/// </remarks>
public static class AuthorizationRecheck
{
    /// <summary>That the re-check itself could not be made: nothing was handed over, it threw, or it did not answer in time.</summary>
    public const string Unreadable = "Authorization could not be re-checked.";

    /// <summary>The refusal a write that had sent nothing gives when the re-check could not be made.</summary>
    public const string UnreadableNothingWritten = Unreadable + " Nothing was written.";

    /// <summary>
    /// The refusal of a write whose re-check could not be made once a write of the same operation had been issued: what
    /// was written before it stands, so it never says nothing was.
    /// </summary>
    public const string UnreadableAfterAWrite = "Access could not be verified for the next change. Check the results before retrying.";

    /// <summary>The refusal of an ask that read a different signed-in account from the one the operation's first ask read.</summary>
    public const string AccountChanged = "The signed-in account changed while this operation was running.";

    /// <summary>
    /// How long a re-check may take. It decides from the operator's token and reads of the section-access store, so a
    /// healthy one answers in milliseconds; a service asks it holding what the write needs - a throttle slot, an open
    /// session, a pooled connection - and must not hold those behind a check that has stalled. Thirty seconds is far
    /// beyond any healthy answer and short beside the two minutes others may already be waiting for the slot. A check
    /// that has not answered by then refuses.
    /// </summary>
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A service's last step before a write: null when the write may go, otherwise the refusal. An authority that was
    /// not handed over refuses.
    /// </summary>
    /// <param name="authority">Everything the write was allowed on, from the page that holds the operator.</param>
    /// <param name="logger">Where an authority that was not handed over is logged.</param>
    /// <param name="write">What is about to be written, as the log line names it: "an unblock".</param>
    public static async Task<WriteRefusal?> RefusalAsync(WriteAuthority? authority, ILogger logger, string write) =>
        (await RefusalNamingTheAccountAsync(authority, logger, write)).Refusal;

    // The same, with the name of the signed-in account this one ask read (null when it read none), handed back with its
    // answer: the send records the account of its own ask, whatever a later ask of the same authority reads.
    private static async Task<(WriteRefusal? Refusal, string? AccountRead)> RefusalNamingTheAccountAsync(
        WriteAuthority? authority, ILogger logger, string write)
    {
        if (authority is null)
        {
            Report(() => logger.LogWarning("No authorization re-check was handed over before {Write} - refusing", write));
            return (WriteRefusal.NotMade(atRecheck: true), null);
        }

        // A service's ask is the re-check whatever was asked before it: the write's first check was made by whoever
        // called the service.
        var (refusal, accountRead) = await authority.AskNamingTheAccountAsync();
        return (refusal is null ? null : refusal with { AtRecheck = true }, accountRead);
    }

    /// <summary>
    /// A service's last step and its write, as one: the ask (<see cref="RefusalAsync(WriteAuthority?, ILogger, string)"/>),
    /// then - in the continuation that resumes after it, with no await between - the circuit's revocation mark read
    /// once more, synchronously, and <paramref name="send"/> called at once when it is not set. The ask is answered on
    /// the thread pool, and its caller may resume only later, when the circuit's dispatcher is free: a revocation that
    /// lands in between refuses here, and nothing is sent.
    /// </summary>
    /// <param name="send">
    /// Hands over a request already built in full - serialized, its command made - before the ask. It must hand it to
    /// the transport in its synchronous part - nothing built, nothing awaited and no other thread before the request -
    /// so that only the handover follows the claim that the write is being issued.
    /// </param>
    /// <remarks>
    /// The claim (<see cref="WriteAuthority.RefusalAtIssue"/>) is made under the revocation's own lock, so a claim and a
    /// revocation are ordered: a circuit revoked first refuses. A revocation that lands after the claim is not caught:
    /// the request is handed over next, and nothing here can call it back.
    /// </remarks>
    public static async Task<SentWrite<T>> SendAsync<T>(WriteAuthority? authority, ILogger logger, string write, Func<Task<T>> send)
    {
        var (refusal, accountRead) = await RefusalNamingTheAccountAsync(authority, logger, write);
        if (refusal is not null)
            return SentWrite<T>.Refused(refusal) with { AccountRead = accountRead };

        // From here to the request, nothing is awaited and nothing is built.
        if (authority!.RefusalAtIssue() is { } revoked)
            return RevokedAtIssue<T>(revoked, logger, write) with { AccountRead = accountRead };

        return SentWrite<T>.Sent(await send()) with { AccountRead = accountRead };
    }

    /// <summary>
    /// <see cref="SendAsync{T}"/> for a write that blocks while it is issued, and so is issued on the thread pool: the
    /// ask, then, on the pool thread that issues the write and immediately before it, the circuit's revocation mark
    /// read once more. A revocation that lands while the write waits for that thread refuses, and nothing is sent.
    /// </summary>
    /// <param name="issue">
    /// Issues a write already built in full before the ask, blocking; it is called only once the claim that the write
    /// is being issued has been made, and builds nothing before it hands the write over.
    /// </param>
    /// <remarks>
    /// A revocation that lands once the claim has been made is not caught: the write is handed over next, and nothing
    /// here can call it back.
    /// </remarks>
    public static async Task<SentWrite<T>> SendOnPoolAsync<T>(WriteAuthority? authority, ILogger logger, string write, Func<T> issue)
    {
        var (refusal, accountRead) = await RefusalNamingTheAccountAsync(authority, logger, write);
        if (refusal is not null)
            return SentWrite<T>.Refused(refusal) with { AccountRead = accountRead };

        return await Task.Run(() =>
        {
            // On the worker, queued and not yet issued: the claim is made here, never before the queueing.
            WorkerQueuedBeforeTheClaim.Value?.Invoke();
            return authority!.RefusalAtIssue() is { } revoked
                ? RevokedAtIssue<T>(revoked, logger, write) with { AccountRead = accountRead }
                : SentWrite<T>.Sent(issue()) with { AccountRead = accountRead };
        });
    }

    /// <summary>
    /// For a test only: run on the worker of <see cref="SendOnPoolAsync{T}"/> once it has been queued and before it
    /// claims the write, in the flow that set it. Null - nothing run - everywhere else.
    /// </summary>
    internal static readonly AsyncLocal<Action?> WorkerQueuedBeforeTheClaim = new();

    private static SentWrite<T> RevokedAtIssue<T>(WriteRefusal revoked, ILogger logger, string write)
    {
        Report(() => logger.LogWarning("The circuit was revoked after the authorization re-check before {Write} had answered - refusing", write));
        return SentWrite<T>.Refused(revoked);
    }

    /// <summary>
    /// The re-check of a caller that still hands over a delegate: null when the operator may still make the change,
    /// otherwise the refusal. Fail closed as every ask here is. The delegate is run on the thread pool, off the
    /// caller's context, so it must only read.
    /// </summary>
    /// <param name="reauthorize">The caller's re-check: null while the operator is authorized, otherwise the refusal.</param>
    /// <param name="logger">Where a re-check that could not be made is logged.</param>
    /// <param name="write">What is about to be written, as the log line names it: "a Send As write".</param>
    /// <param name="bound">How long to wait for the answer; <see cref="Bound"/> when not given.</param>
    public static async Task<string?> RefusalAsync(Func<Task<string?>>? reauthorize, ILogger logger, string write, TimeSpan? bound = null)
    {
        if (reauthorize is null)
        {
            Report(() => logger.LogWarning("No authorization re-check was handed over before {Write} - refusing", write));
            return UnreadableNothingWritten;
        }

        var (made, refusal) = await AskAsync(reauthorize, logger, write, bound ?? Bound);
        return made ? refusal : UnreadableNothingWritten;
    }

    /// <summary>The answer, or that it could not be had: the ask threw, or the bound ran out.</summary>
    /// <param name="whenLost">Called first when the bound runs out, before anything else is done: what the ask goes on to do after that is not taken.</param>
    internal static async Task<(bool Made, T? Answer)> AskAsync<T>(
        Func<Task<T>> ask, ILogger logger, string write, TimeSpan bound, Action? whenLost = null)
    {
        // On the pool, never inline. Run inline, an ask that stalls before its first await - a store read that blocks -
        // never hands back a task for the bound to apply to, and holds its caller for as long as the stall lasts.
        var asking = Task.Run(ask);
        try
        {
            return (true, await asking.WaitAsync(bound));
        }
        catch (TimeoutException) when (!asking.IsCompleted)
        {
            whenLost?.Invoke();
            // The check runs on behind the refusal; what it ends with is nobody's to act on, and must not go unobserved.
            _ = asking.ContinueWith(late => _ = late.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Report(() => logger.LogWarning("The authorization re-check before {Write} did not answer within {Seconds} seconds - refusing", write, bound.TotalSeconds));
            return (false, default);
        }
        catch (Exception ex)
        {
            Report(() => logger.LogWarning(ex, "The authorization re-check before {Write} could not be made - refusing", write));
            return (false, default);
        }
    }

    // A logging provider that throws decides nothing here: the refusal stands, and is not turned into an exception
    // for its caller to file as something else.
    internal static void Report(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>
/// What became of a write handed to <see cref="AuthorizationRecheck.SendAsync{T}"/>: refused before anything was sent,
/// or sent, with what sending it returned.
/// </summary>
/// <param name="Refusal">The refusal; null when the write was sent.</param>
/// <param name="Result">What sending the write returned; the default when it was refused.</param>
public readonly record struct SentWrite<T>(WriteRefusal? Refusal, T? Result)
{
    /// <summary>
    /// The name of the signed-in account this send's own ask read: given on a refusal made after the read and when the
    /// write was sent, null when that ask read no name - as <see cref="OperatorRecheck.AccountRead"/>, with the same cases.
    /// </summary>
    public string? AccountRead { get; init; }

    internal static SentWrite<T> Refused(WriteRefusal refusal) => new(refusal, default);

    internal static SentWrite<T> Sent(T result) => new(null, result);
}

/// <summary>
/// The last check of a write a pooled connection issues: the ask, awaited with the connection held
/// (<see cref="AskAsync"/>), and the circuit's revocation mark, read on the thread that issues the write's first
/// command, immediately before it (<see cref="AtTheCommand"/>). Each answers null when the write may go and otherwise
/// the refusal's message; the refusal itself is <see cref="Refusal"/>. Asked again in full on every attempt.
/// </summary>
public sealed class CommandRecheck(WriteAuthority? authority, ILogger logger, string write)
{
    private WriteRefusal? _refusal;
    private readonly Func<Task<string?>>? _reauthorize;

    /// <summary>
    /// The same last check for a caller that re-checks through a delegate of its own: the delegate is asked, bounded and
    /// fail closed (<see cref="ExchangeServiceBase.RefusalOfTheRecheck"/>), and there is no circuit mark to read at the
    /// command.
    /// </summary>
    public CommandRecheck(Func<Task<string?>> reauthorize, ILogger logger, string write) : this(authority: null, logger, write) =>
        _reauthorize = reauthorize;

    /// <summary>The refusal of the last attempt's check; null while none refused.</summary>
    public WriteRefusal? Refusal => Volatile.Read(ref _refusal);

    internal async Task<string?> AskAsync()
    {
        var refusal = _reauthorize is { } reauthorize
            ? await ExchangeServiceBase.RefusalOfTheRecheck(reauthorize, logger, write) is { } said
                ? new WriteRefusal(said, WriteRefusal.AuthorizationStep, AtRecheck: true)
                : null
            : await AuthorizationRecheck.RefusalAsync(authority, logger, write);
        Volatile.Write(ref _refusal, refusal);
        return refusal?.Message;
    }

    // Synchronous, on the thread that issues the command. A revocation that lands once the command has been issued is
    // not caught: it is already on its way to the far end, and nothing here can call it back.
    internal string? AtTheCommand()
    {
        if (authority?.RefusalAtIssue() is not { } revoked)
            return null;

        Volatile.Write(ref _refusal, revoked);
        AuthorizationRecheck.Report(() => logger.LogWarning(
            "The circuit was revoked after the authorization re-check before {Write} had answered - refusing", write));
        return revoked.Message;
    }
}

/// <summary>
/// A refusal of a write's authorization check: what the operator is shown, what refused, and what the refusal's row
/// records. It is recorded by what refused, the same way wherever in the flow it was found.
/// </summary>
/// <param name="Message">What the operator is shown.</param>
/// <param name="RefusedAt">The step that refused, as the row's <c>refusedAt</c> names it.</param>
/// <param name="AuditDetail">What the row records as its error; <paramref name="Message"/> when not given.</param>
/// <param name="AtRecheck">The refusal was found at a re-check, after the write's first check had passed.</param>
public sealed record WriteRefusal(string Message, string RefusedAt, string? AuditDetail = null, bool AtRecheck = false)
{
    /// <summary>The step of a refused policy, and of a check that could not be made.</summary>
    public const string AuthorizationStep = "Authorization";

    /// <summary>The step of a protected target the operator may not service.</summary>
    public const string ProtectedPrincipalStep = "ProtectedPrincipalCheck";

    /// <summary>The step of an ask that read a different signed-in account from the one the operation's first ask read.</summary>
    public const string AccountChangedStep = "AccountChanged";

    /// <summary>The row field that says a refusal was found at the re-check rather than at the write's first check.</summary>
    public const string AtRecheckKey = "foundAtRecheck";

    /// <summary>What the row records as its error.</summary>
    public string Recorded => AuditDetail ?? Message;

    /// <summary>
    /// The refusal is that the check could not be made, not that something the write needs is not held - before any write
    /// of the operation was issued, or after one.
    /// </summary>
    public bool CouldNotBeMade =>
        Message is AuthorizationRecheck.UnreadableNothingWritten or AuthorizationRecheck.UnreadableAfterAWrite;

    /// <summary>
    /// What refused is the write's target - a protected principal the operator may not service - and not the
    /// operator's own permission. A module announces a refusal by this, the same way wherever it was found.
    /// </summary>
    public bool OfTheTarget => RefusedAt == ProtectedPrincipalStep;

    /// <summary>
    /// The refusal row's extra fields: where it was refused, that nothing was attempted, and - for one found at a
    /// re-check - that it was.
    /// </summary>
    public Dictionary<string, object?> Extra()
    {
        var extra = SelfGrantRefusalRecord.RefusalExtra(RefusedAt);
        if (AtRecheck)
            extra[AtRecheckKey] = true;
        return extra;
    }

    internal static WriteRefusal NotMade(bool atRecheck) =>
        new(AuthorizationRecheck.UnreadableNothingWritten, AuthorizationStep, AtRecheck: atRecheck);
}

/// <summary>
/// What a page's own ask answered, before the write's target is known: the operator, read afresh, when everything the
/// write needs of them is held; otherwise the refusal.
/// </summary>
public readonly record struct OperatorRecheck(ClaimsPrincipal? Operator, WriteRefusal? Refusal)
{
    /// <summary>The operator holds what the write needs.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(Operator))]
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(false, nameof(Refusal))]
    public bool Granted => Operator is not null && Refusal is null;

    /// <summary>
    /// The name of the signed-in account this ask read, granted or refused - so a refusal can be recorded under the account
    /// that made the click. It is taken once, inside the ask's bound, as soon as the principal and its account SID have been
    /// read, so an ask that then refused, or could not decide, or ran out of time still names it. Null when no name was
    /// taken: the circuit was marked revoked before the read; the read itself failed, or had not answered when the ask ran
    /// out of time; the principal read carries no usable account SID, or was not signed in; or reading its name threw or
    /// gave an empty or blank name.
    /// </summary>
    public string? AccountRead { get; init; }

    // Best effort: a name that cannot be read is no name, and decides nothing about the ask.
    internal static string? NameOf(ClaimsPrincipal? read)
    {
        try
        {
            return read?.Identity is { IsAuthenticated: true, Name: { } name } && !string.IsNullOrWhiteSpace(name) ? name : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>
/// The name of the signed-in account one ask read, taken once by the ask and kept by the caller that waited for it. When
/// the caller stops waiting it closes the note, and a name the abandoned ask reads afterwards is not taken.
/// </summary>
internal sealed class AccountNameNote
{
    private static readonly object Closed = new();
    private object? _state;

    /// <summary>The name taken; null when none was, or it came after the note was closed.</summary>
    public string? Name => Volatile.Read(ref _state) as string;

    public void Note(string? name)
    {
        if (name is not null)
            Interlocked.CompareExchange(ref _state, name, null);
    }

    public void Close() => Interlocked.CompareExchange(ref _state, Closed, null);
}

/// <summary>What a requirement added with <see cref="WritePermission.Also"/> is asked with: the operator as read for this ask.</summary>
/// <param name="Operator">The operator the circuit holds now.</param>
/// <param name="Holds">Whether that operator holds the policy named, asked when called.</param>
public sealed record WriteAsk(ClaimsPrincipal Operator, Func<string, Task<bool>> Holds);

/// <summary>
/// What a write needs of its operator: the policies, and whatever else a module adds. Built once, by the page, from
/// what its first check uses. It answers a page's own asks (<see cref="AskOperatorAsync"/>); the ask that authorizes a
/// write is its <see cref="WriteAuthority"/>'s, which exists only once the write's target is accounted for
/// (<see cref="ForTarget"/>). A module's enablement needs no entry of its own: a policy fails while its module is
/// disabled (<c>GroupAuthorizationHandler</c>).
/// </summary>
public sealed class WritePermission
{
    private readonly AuthenticationStateProvider _authState;
    private readonly IAuthorizationService _authorization;
    private readonly CircuitRevocation _revocation;
    private readonly ILogger _logger;
    private readonly string _write;
    private readonly ImmutableList<Policy> _policies;
    private readonly ImmutableList<Func<WriteAsk, Task<WriteRefusal?>>> _also;
    private readonly AskCounter _asks;

    // Otherwise is set for a requirement of RequiringEither only: that requirement, and no other, is held by the alternative
    // for an operator who does not hold the policy.
    private sealed record Policy(string Name, string Denied, string? AuditDetail, Func<WriteAsk, Task<WriteRefusal?>>? Otherwise = null);

    // Counted across a permission and everything built from it: the first ask is the write's check, each later one a re-check.
    // Every ask is also held to the signed-in account the first ask read: one operation runs on one account's authority.
    // And it notes when a write of the operation has been claimed: a check that could not be made after that does not say
    // nothing was written.
    private sealed class AskCounter
    {
        private int _count;
        private string? _account;
        private int _writeClaimed;

        public AskCounter()
        {
        }

        // A count that starts held to an account another operation's first ask read; null when that ask read none, and
        // then no ask of this count can be made (see HeldToTheAccountOf).
        public AskCounter(string? heldTo)
        {
            _account = heldTo;
            HeldToNoAccount = heldTo is null;
        }

        public bool HeldToNoAccount { get; }

        public string? Account => Volatile.Read(ref _account);

        public bool NextIsARecheck() => Interlocked.Increment(ref _count) > 1;

        public void NoteAWriteClaimed() => Volatile.Write(ref _writeClaimed, 1);

        public bool AWriteWasClaimed => Volatile.Read(ref _writeClaimed) == 1;

        // Set once, by the first ask that read an account; true when account is that one.
        public bool IsTheOperationsAccount(string account) =>
            string.Equals(Interlocked.CompareExchange(ref _account, account, null) ?? account, account, StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="authState">The circuit's authentication state, read afresh at every ask.</param>
    /// <param name="authorization">The authorization service every policy is asked of.</param>
    /// <param name="revocation">The circuit's revocation: an ask on a circuit marked revoked refuses, whatever principal it still holds.</param>
    /// <param name="logger">Where an ask that could not be made is logged.</param>
    /// <param name="write">What is to be written, as the log line names it: "an MFA reset".</param>
    public WritePermission(
        AuthenticationStateProvider authState, IAuthorizationService authorization, CircuitRevocation revocation, ILogger logger, string write)
        : this(authState, authorization, revocation, logger, write, [], [], new AskCounter(), AuthorizationRecheck.Bound)
    {
    }

    private WritePermission(
        AuthenticationStateProvider authState, IAuthorizationService authorization, CircuitRevocation revocation, ILogger logger, string write,
        ImmutableList<Policy> policies, ImmutableList<Func<WriteAsk, Task<WriteRefusal?>>> also, AskCounter asks, TimeSpan bound)
    {
        _authState = authState;
        _authorization = authorization;
        _revocation = revocation;
        _logger = logger;
        _write = write;
        _policies = policies;
        _also = also;
        _asks = asks;
        Bound = bound;
    }

    /// <summary>How long an ask may take; <see cref="AuthorizationRecheck.Bound"/> unless <see cref="WithBound"/> says otherwise.</summary>
    internal TimeSpan Bound { get; }

    /// <summary>The same permission with another bound. A test seam, because a test cannot wait thirty seconds for a stall.</summary>
    internal WritePermission WithBound(TimeSpan bound) =>
        new(_authState, _authorization, _revocation, _logger, _write, _policies, _also, _asks, bound);

    /// <summary>The write also needs <paramref name="policy"/>.</summary>
    /// <param name="policy">The policy the operator must hold.</param>
    /// <param name="denied">What an operator who does not hold it is shown.</param>
    /// <param name="auditDetail">What that refusal's row records; <paramref name="denied"/> when not given.</param>
    public WritePermission Requiring(string policy, string denied, string? auditDetail = null) =>
        new(_authState, _authorization, _revocation, _logger, _write, _policies.Add(new Policy(policy, denied, auditDetail)), _also, _asks, Bound);

    /// <summary>
    /// The write also needs what <paramref name="requirement"/> decides of the operator as read at each ask: null while
    /// it holds, otherwise the refusal. For what a module allows a write on beyond its policies - a level, a kill switch
    /// of another module. It runs on the thread pool and must only read.
    /// </summary>
    public WritePermission Also(Func<WriteAsk, Task<WriteRefusal?>> requirement) =>
        new(_authState, _authorization, _revocation, _logger, _write, _policies, _also.Add(requirement), _asks, Bound);

    /// <summary>
    /// The write also needs <paramref name="policy"/> or, for an operator who does not hold it, what
    /// <paramref name="otherwise"/> decides of the operator as read at that ask: null when it grants, otherwise its refusal.
    /// For a write allowed on a policy or a grant of another kind - a module admin's - where <see cref="Requiring"/> and
    /// <see cref="Also"/> need every part to hold. The policy is asked first, and the alternative only when it is not held.
    /// Held by either, the write may go; the policy refused and the alternative refusing, it is refused in
    /// <paramref name="denied"/>; a part that could not be read - the policy (its store unreadable, or its check throwing), an alternative that throws or answers
    /// that it could not be decided (<see cref="WriteRefusal.CouldNotBeMade"/>) - with the other not granting, the ask is one
    /// that could not be made, never a denial and never a grant. The alternative runs on the thread pool and must only read.
    /// </summary>
    /// <param name="policy">
    /// The policy that allows the write on its own. Only this requirement is answered as the either-or: another requirement
    /// of the same policy, and an <see cref="Also"/> that asks it, are answered by the policy alone.
    /// </param>
    /// <param name="otherwise">Asked only of an operator who does not hold <paramref name="policy"/>.</param>
    /// <param name="denied">What an operator who holds neither is shown.</param>
    /// <param name="auditDetail">What that refusal's row records; <paramref name="denied"/> when not given.</param>
    public WritePermission RequiringEither(string policy, Func<WriteAsk, Task<WriteRefusal?>> otherwise, string denied, string? auditDetail = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policy);
        ArgumentNullException.ThrowIfNull(otherwise);
        return new(_authState, _authorization, _revocation, _logger, _write,
            _policies.Add(new Policy(policy, denied, auditDetail, otherwise)), _also, _asks, Bound);
    }

    /// <summary>
    /// This permission, for a second write made within the operation <paramref name="earlier"/> was asked for, held to
    /// the signed-in account that operation's first ask read: an ask of it that reads another account is refused as
    /// <see cref="AuthorizationRecheck.AccountChanged"/>. It keeps its own policies, its own count of asks (its first ask
    /// is not a re-check) and its own claim of a write. Where <paramref name="earlier"/> has read no account yet, no ask
    /// of it can be made: each is refused as a check that could not be made, so it never runs on an account nobody
    /// checked.
    /// </summary>
    /// <param name="earlier">The permission the operation's first ask was made of; its account is taken now, once.</param>
    public WritePermission HeldToTheAccountOf(WritePermission earlier)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        return new(_authState, _authorization, _revocation, _logger, _write, _policies, _also, new AskCounter(earlier._asks.Account), Bound);
    }

    // Whether the operator holds a requirement: its policy, or - for a requirement of RequiringEither - its policy or its
    // alternative. Held when the policy is held or the alternative grants; not held when the policy is refused and the
    // alternative refuses; and a throw - the ask could not be made - when a part could not be read and the other does not
    // grant.
    private async Task<bool> HoldsAsync(ClaimsPrincipal operatorNow, Policy policy)
    {
        if (policy.Otherwise is not { } otherwise)
            return await HoldsAsync(operatorNow, policy.Name);

        // A policy that throws could not be read, as one whose store could not be: the alternative may still grant.
        AuthorizationResult? held;
        try
        {
            held = await _authorization.AuthorizeAsync(operatorNow, policy.Name);
        }
        catch (Exception)
        {
            held = null;
        }

        if (held is { Succeeded: true })
            return true;

        WriteRefusal? alternative;
        try
        {
            alternative = await otherwise(new WriteAsk(operatorNow, other => HoldsAsync(operatorNow, other)));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"The alternative to the {policy.Name} permission could not be decided.", ex);
        }

        if (alternative is null)
            return true;
        if (held is null || alternative.CouldNotBeMade || AuthorizationStoreUnreadable.IsWhy(held))
            throw new InvalidOperationException($"Neither the {policy.Name} permission nor its alternative could be decided.");
        return false;
    }

    /// <summary>
    /// A page's own ask, made before the write's target is known or before the service is called: the operator when
    /// everything stated here holds, otherwise the refusal. It does not authorize a write - only a
    /// <see cref="WriteAuthority"/> does - so no service asks it.
    /// </summary>
    public async Task<OperatorRecheck> AskOperatorAsync()
    {
        var atRecheck = _asks.NextIsARecheck();
        // The account's name is noted by the ask as soon as it is read, so an ask that then could not be decided still names it.
        var name = new AccountNameNote();
        var (made, answer) = await AuthorizationRecheck.AskAsync(() => DecideAsync(null, name), _logger, _write, Bound, name.Close);
        var accountRead = name.Name;
        if (!made)
            return new OperatorRecheck(null, AfterAnyWrite(WriteRefusal.NotMade(atRecheck))) { AccountRead = accountRead };

        return (AccountChangedRefusal(answer.Account) ?? answer.Refusal) is { } refusal
            ? new OperatorRecheck(null, AfterAnyWrite(refusal) with { AtRecheck = atRecheck }) { AccountRead = accountRead }
            : new OperatorRecheck(answer.Operator, null) { AccountRead = accountRead };
    }

    /// <summary>
    /// A question of the operator as read now - a level worked out from the policies they hold - asked as every ask
    /// here is: bounded, and fail closed. A policy whose store could not be read, an ask that throws or does not answer,
    /// and a circuit marked revoked answer with the refusal, never with an answer worked out from a read that failed.
    /// It authorizes nothing, and is not counted as one of the write's checks.
    /// </summary>
    /// <param name="question">Asked of the operator; <see cref="WriteAsk.Holds"/> answers each policy it asks.</param>
    public async Task<(T? Answer, WriteRefusal? Refusal)> AskOfOperatorAsync<T>(Func<WriteAsk, Task<T>> question)
    {
        var (made, answer) = await AuthorizationRecheck.AskAsync(async () =>
        {
            if (_asks.HeldToNoAccount)
                throw new InvalidOperationException("A write permission held to an earlier ask's account, which read none, cannot be asked.");
            if (_revocation.IsRevoked)
                return (false, default(T), (string?)null);

            var operatorNow = (await _authState.GetAuthenticationStateAsync()).User;
            var account = AccountOf(operatorNow);
            return (true, await question(new WriteAsk(operatorNow, policy => HoldsAsync(operatorNow, policy))), account);
        }, _logger, _write, Bound);

        if (!made)
            return (default, AfterAnyWrite(WriteRefusal.NotMade(atRecheck: false)));
        if (AccountChangedRefusal(answer.Item3) is { } changed)
            return (default, changed);
        return answer.Item1 ? (answer.Item2, null) : (default, PolicyRefusal(_policies[0]));
    }

    /// <summary>
    /// Everything the write was allowed on: this permission, and the protected-principal decision for the write's
    /// target. What a service takes and asks last.
    /// </summary>
    /// <param name="target">
    /// What the protected-principal check found of the write's target. It has to be stated: a write whose target the
    /// check does not cover says so with <see cref="TargetProtection.NotAPrincipal"/>.
    /// </param>
    public WriteAuthority ForTarget(TargetProtection target)
    {
        // Leaving the target out is not a statement that the check does not apply: that is NotAPrincipal's to say.
        ArgumentNullException.ThrowIfNull(target);
        return new(this, target);
    }

    /// <param name="name">Given, it is noted the name of the account the ask read, as soon as it is read, and closed if the ask runs out of time.</param>
    internal async Task<(bool Made, Decision Answer, bool AtRecheck)> AskAsync(TargetProtection target, AccountNameNote? name = null)
    {
        var atRecheck = _asks.NextIsARecheck();
        var (made, answer) = await AuthorizationRecheck.AskAsync(() => DecideAsync(target, name), _logger, _write, Bound, name is null ? null : name.Close);
        if (made && AccountChangedRefusal(answer.Account) is { } changed)
            answer = new Decision(null, null, changed);
        return (made, answer, atRecheck);
    }

    /// <param name="Account">The signed-in account the ask read; null when it read none.</param>
    internal readonly record struct Decision(ClaimsPrincipal? Operator, string? ServicedNote, WriteRefusal? Refusal, string? Account = null);

    // The account of a signed-in operator: its account SID, the one the session revalidation checks. Null for a principal
    // that is not signed in, which its policies refuse. A signed-in principal without one cannot be held to an account, so
    // the ask cannot be made - as it cannot for one whose account cannot be read from the one identity its name is.
    private static string? AccountOf(ClaimsPrincipal operatorNow)
    {
        if (operatorNow.Identity?.IsAuthenticated != true)
            return null;

        var sid = OperatorAccessCheck.AccountSidOf(operatorNow);
        return CircuitMembershipRevalidator.IsAccountSid(sid)
            ? sid
            : throw new InvalidOperationException("The signed-in principal carries no usable account SID.");
    }

    // Null while the account read is the operation's, or none was read; otherwise the refusal. Taken by the caller that
    // waited, never by the ask itself: one abandoned at the bound must not bind the operation late.
    private WriteRefusal? AccountChangedRefusal(string? account)
    {
        if (account is null || _asks.IsTheOperationsAccount(account))
            return null;

        AuthorizationRecheck.Report(() => _logger.LogWarning("The signed-in account changed before {Write} - refusing", _write));
        return new WriteRefusal(AuthorizationRecheck.AccountChanged, WriteRefusal.AccountChangedStep);
    }

    // One ask, all of it, of the operator as read here. Reads only: it may be abandoned at the bound and finish late.
    private async Task<Decision> DecideAsync(TargetProtection? target, AccountNameNote? name = null)
    {
        if (_policies.IsEmpty)
            throw new InvalidOperationException("A write permission that names no policy cannot be asked.");
        if (_asks.HeldToNoAccount)
            throw new InvalidOperationException("A write permission held to an earlier ask's account, which read none, cannot be asked.");

        // A circuit marked revoked keeps its principal until the revocation has been logged and audited. The mark is
        // read first, and again last for a revocation that lands while this ask runs.
        string? account = null;
        if (_revocation.IsRevoked)
            return Refused(_policies[0]);

        var operatorNow = (await _authState.GetAuthenticationStateAsync()).User;
        account = AccountOf(operatorNow);
        // The name is read here, once, as an immutable string, and never again from the live identity. Best effort: a
        // name that throws is no name, and the ask goes on as it would have. It is read inside the ask's bound, so a name
        // read that stalls holds the ask as a policy's own read of the name does.
        name?.Note(OperatorRecheck.NameOf(operatorNow));
        foreach (var policy in _policies)
        {
            if (!await HoldsAsync(operatorNow, policy))
                return Refused(policy);
        }

        var ask = new WriteAsk(operatorNow, policy => HoldsAsync(operatorNow, policy));
        foreach (var requirement in _also)
        {
            if (await requirement(ask) is { } refusal)
                return new Decision(null, null, refusal, account);
        }

        string? servicedNote = null;
        if (target is not null)
        {
            var (note, refusal) = target.Decide(operatorNow);
            if (refusal is not null)
                return new Decision(null, null, refusal, account);
            servicedNote = note;
        }

        return _revocation.IsRevoked ? Refused(_policies[0]) : new Decision(operatorNow, servicedNote, null, account);

        Decision Refused(Policy policy) => new(null, null, PolicyRefusal(policy), account);
    }

    private static WriteRefusal PolicyRefusal(Policy policy) =>
        new(policy.Denied, WriteRefusal.AuthorizationStep, policy.AuditDetail);

    /// <summary>
    /// The claim that a write is being issued now, made under the revocation's own lock
    /// (<see cref="CircuitRevocation.TryClaimWrite"/>): null when it is made, otherwise the refusal an ask on a revoked
    /// circuit gives.
    /// </summary>
    internal WriteRefusal? ClaimTheWrite()
    {
        if (!_revocation.TryClaimWrite())
            return PolicyRefusal(_policies[0]);

        _asks.NoteAWriteClaimed();
        return null;
    }

    /// <summary>
    /// A refusal that says the check could not be made, in the words for once a write of this operation has been claimed
    /// (<see cref="AuthorizationRecheck.UnreadableAfterAWrite"/>) when one has; any other refusal as it is.
    /// </summary>
    internal WriteRefusal AfterAnyWrite(WriteRefusal refusal) =>
        refusal.CouldNotBeMade && _asks.AWriteWasClaimed ? refusal with { Message = AuthorizationRecheck.UnreadableAfterAWrite } : refusal;

    // Whether the operator holds the policy. One that failed because the store deciding it could not be read is not
    // a refusal of the operator - nothing is known of their access - so it throws: the ask is one that could not be
    // made, which refuses as every such ask does and says so in those words.
    private async Task<bool> HoldsAsync(ClaimsPrincipal operatorNow, string policy)
    {
        var result = await _authorization.AuthorizeAsync(operatorNow, policy);
        if (!result.Succeeded && AuthorizationStoreUnreadable.IsWhy(result))
            throw new InvalidOperationException($"The store that decides the {policy} permission could not be read.");

        return result.Succeeded;
    }
}

/// <summary>
/// What the protected-principal check found of a write's target, in the form the re-check needs: whether the target is
/// protected and, when it is, how to decide again who may service it. The target's protection is decided once, by the
/// check the write makes of it; who may service a protected target is decided again at every ask, from the servicer
/// entry as it stands then.
/// </summary>
public sealed class TargetProtection
{
    private readonly Func<ClaimsPrincipal, (string? Note, bool CouldNotBeRead)>? _servicedNote;
    private readonly WriteRefusal? _notServiced;

    private TargetProtection(Func<ClaimsPrincipal, (string? Note, bool CouldNotBeRead)>? servicedNote, WriteRefusal? notServiced)
    {
        _servicedNote = servicedNote;
        _notServiced = notServiced;
    }

    /// <summary>The check ran and the target is not protected: nothing of it is asked again.</summary>
    public static TargetProtection NotProtected { get; } = new(null, null);

    /// <summary>
    /// The write has no target the protected-principal check covers. <paramref name="why"/> is for the reader: it is
    /// the statement that the check does not apply, where leaving the target out would be an omission.
    /// </summary>
    public static TargetProtection NotAPrincipal(string why)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(why);
        return NotProtected;
    }

    /// <summary>
    /// The target is protected, and the write goes only for an operator who may service it in
    /// <paramref name="moduleId"/>. Asked again at every ask, of the operator as read then and the servicer entry as it
    /// stands then; the note it answers with names the grant that holds at that ask.
    /// </summary>
    /// <param name="matchedRules">The protection rules the target matched.</param>
    /// <param name="qualifier">The note's qualifier, as the first check's note carries it.</param>
    /// <param name="notServiced">The refusal of an operator who may not service it, in the first check's own words.</param>
    public static TargetProtection Protected(
        ProtectedPrincipalServicerService servicers, string moduleId, IEnumerable<string> matchedRules, string? qualifier,
        WriteRefusal notServiced)
    {
        var rules = matchedRules.ToArray();
        return new TargetProtection(
            operatorNow => ProtectedPrincipalServicing.Servicing(servicers, operatorNow, moduleId, rules, qualifier), notServiced);
    }

    /// <summary>
    /// The note of the grant that holds now, or the refusal; neither for a target that is not protected. A servicer
    /// entry that could not be read is a check that could not be made, refused in those words, and never the
    /// protected target's refusal.
    /// </summary>
    internal (string? Note, WriteRefusal? Refusal) Decide(ClaimsPrincipal operatorNow)
    {
        if (_servicedNote is null)
            return (null, null);

        var (note, couldNotBeRead) = _servicedNote(operatorNow);
        if (note is not null)
            return (note, null);
        return (null, couldNotBeRead ? WriteRefusal.NotMade(atRecheck: false) : _notServiced);
    }
}

/// <summary>
/// Everything one write was allowed on - what it needs of the operator, and the protected-principal decision for its
/// target - asked again, afresh, as one call. A service asks it as the last thing it awaits before it sends the write
/// (<see cref="AuthorizationRecheck.SendAsync{T}"/> and its kin, which read the circuit's revocation mark once more
/// immediately before the write is issued), before each write when it sends several, and again before a retry.
/// </summary>
public sealed class WriteAuthority
{
    private readonly WritePermission _permission;
    private readonly TargetProtection _target;

    internal WriteAuthority(WritePermission permission, TargetProtection target)
    {
        _permission = permission;
        _target = target;
    }

    /// <summary>
    /// The servicer note of the last ask that let a write go: who may service the protected target, by the grant that
    /// held at that ask. Null for a target that is not protected, and until an ask has allowed a write. The row of a
    /// write that was sent carries this one; the row of a refusal that sent nothing carries none.
    /// </summary>
    public string? ServicedNote { get; private set; }

    /// <summary>Null when the write may go, otherwise the refusal. Fail closed: an ask that could not be made refuses.</summary>
    public async Task<WriteRefusal?> AskAsync() => (await AskNamingTheAccountAsync()).Refusal;

    /// <summary>
    /// <see cref="AskAsync"/>, with the name of the signed-in account this one ask read, handed back with its answer:
    /// null when it read none - with the same meaning and the same cases as <see cref="OperatorRecheck.AccountRead"/>.
    /// </summary>
    internal async Task<(WriteRefusal? Refusal, string? AccountRead)> AskNamingTheAccountAsync()
    {
        var name = new AccountNameNote();
        var (made, answer, atRecheck) = await _permission.AskAsync(_target, name);
        if (!made)
            return (_permission.AfterAnyWrite(WriteRefusal.NotMade(atRecheck)), name.Name);
        if (answer.Refusal is { } refusal)
            return (_permission.AfterAnyWrite(refusal) with { AtRecheck = atRecheck }, name.Name);

        // Taken here, by the caller that waited, never by the ask itself: one abandoned at the bound must not set it late.
        ServicedNote = answer.ServicedNote;
        return (null, name.Name);
    }

    /// <summary>
    /// The claim that the write is being issued, made synchronously by the code that issues it, immediately before it
    /// hands the request over, under the revocation's own lock: null when it is made and the write may go, otherwise
    /// the refusal an ask on a revoked circuit gives. A grant the ask answered before the circuit was revoked does not
    /// carry the write. A revocation that lands after the claim is not caught: the request is handed over next.
    /// </summary>
    internal WriteRefusal? RefusalAtIssue()
    {
        if (_permission.ClaimTheWrite() is not { } revoked)
            return null;

        ServicedNote = null;
        return revoked with { AtRecheck = true };
    }
}

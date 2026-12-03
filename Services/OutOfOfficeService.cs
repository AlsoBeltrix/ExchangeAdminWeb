using System.Management.Automation;
using System.Net;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

/// <summary>The side of a hybrid environment a mailbox lives on.</summary>
public enum OutOfOfficeSide
{
    ExchangeOnline,
    OnPremises,
}

/// <summary>
/// Where a mailbox's auto-reply is read and written, as the location read answered - or why it may be neither read nor
/// written. There is no location without that read: a refusal has no side, so nothing that is handed one can take a
/// mailbox whose location was not read for a cloud mailbox.
/// </summary>
public sealed record OutOfOfficeLocation
{
    private OutOfOfficeLocation(OutOfOfficeSide? side, string? refusal)
    {
        Side = side;
        Refusal = refusal;
    }

    /// <summary>The side the mailbox lives on; null when the location read refused.</summary>
    public OutOfOfficeSide? Side { get; }

    /// <summary>Why the mailbox may be neither read nor written; null when it has a side.</summary>
    public string? Refusal { get; }

    public static OutOfOfficeLocation ExchangeOnline { get; } = new(OutOfOfficeSide.ExchangeOnline, null);

    public static OutOfOfficeLocation OnPremises { get; } = new(OutOfOfficeSide.OnPremises, null);

    public static OutOfOfficeLocation Refused(string refusal) => new(null, refusal);
}

/// <summary>
/// What became of one auto-reply write: its result, and whether the change was sent to Exchange - false when it was
/// refused before anything was sent, true once the command went out, null when the path cannot say.
/// </summary>
public sealed record OutOfOfficeWrite(PermissionResult Result, bool? Sent)
{
    /// <summary>
    /// What is in place, when Exchange accepted the write and a read-back shows it is not what was asked; null for every
    /// other outcome. Such a write is not a success and not a change that was not made.
    /// </summary>
    internal AutoReplyInPlace? InPlace { get; init; }

    /// <summary>
    /// The change the mailbox owner's notice describes when the result is not a success and the owner is affected all
    /// the same: the auto-reply is in the state asked for, with something else of it differing. Null otherwise - a
    /// result that is not a success then tells the owner nothing.
    /// </summary>
    public OutOfOfficeRequest? OwnerNotice { get; init; }

    /// <summary>
    /// The refusal of the authorization re-check the write asked immediately before its command, when it refused and
    /// nothing was sent; null otherwise. The page records it as the refusal it is, not as a failed change.
    /// </summary>
    public WriteRefusal? RecheckRefusal { get; init; }
}

/// <summary>
/// What a read-back found in place after a write Exchange accepted: the state in place, and the settings the write sent
/// that are in place as asked and the ones that are not, each by its parameter name.
/// </summary>
internal sealed record AutoReplyInPlace(string State, IReadOnlyList<string> AsAsked, IReadOnlyList<string> NotAsAsked);

/// <summary>What a read-back says of one setting a write sent.</summary>
internal enum ReadBackVerdict
{
    /// <summary>In place as asked.</summary>
    AsAsked,

    /// <summary>In place, and not what was asked.</summary>
    Differs,

    /// <summary>What is in place cannot be compared with what was asked: a time with no zone, or one this app cannot read.</summary>
    NotComparable,
}

/// <summary>One setting a write sent, as the read-back shows it: its parameter name, the words for it, and the verdict.</summary>
internal sealed record ReadBackFinding(string Setting, string Words, ReadBackVerdict Verdict);

/// <summary>
/// What one auto-reply write sends beside the mailbox: the state, each message that has text and, for a schedule, its
/// two instants. One definition for both sides, and for what a read-back is compared with.
/// </summary>
internal sealed record AutoReplyChange(string State, string? InternalMessage, string? ExternalMessage, DateTime? StartUtc, DateTime? EndUtc)
{
    /// <summary>The parameters of <c>Set-MailboxAutoReplyConfiguration</c> after <c>-Identity</c>, in the order sent.</summary>
    public IEnumerable<(string Name, object Value)> Parameters()
    {
        yield return ("AutoReplyState", State);

        if (State != "Disabled")
        {
            if (!string.IsNullOrWhiteSpace(InternalMessage))
                yield return ("InternalMessage", InternalMessage);
            if (!string.IsNullOrWhiteSpace(ExternalMessage))
                yield return ("ExternalMessage", ExternalMessage);
        }

        if (State == "Scheduled")
        {
            if (StartUtc.HasValue)
                yield return ("StartTime", StartUtc.Value);
            if (EndUtc.HasValue)
                yield return ("EndTime", EndUtc.Value);
        }
    }
}

public class OutOfOfficeService : ExchangeServiceBase
{
    /// <summary>The module whose own on-premises Exchange credential every on-premises read and write here uses.</summary>
    internal const string ModuleId = "OutOfOffice";

    /// <summary>The right an on-premises write's <see cref="PermissionResult.UnconfirmedRights"/> names when its outcome is unknown.</summary>
    internal const string AutoReplyRight = "AutoReply";

    /// <summary>How a refusal before a read ends.</summary>
    internal const string NothingRead = "Nothing was read.";

    public OutOfOfficeService(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<OutOfOfficeService> logger, IConfiguration config,
        ModuleCredentialService moduleCredentials, OperationTraceService operationTrace)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "", moduleCredentials, ModuleId, operationTrace) { }

    // -------------------------------------------------------------------------
    // Where the mailbox lives
    // -------------------------------------------------------------------------

    /// <summary>
    /// Where the validated mailbox lives, by the read Mailbox Permissions and Calendar Permissions route by, asked by
    /// its GUID. Never throws: no validated mailbox, a location that could not be read and a mailbox neither side
    /// holds each come back as a refusal, and a refusal is never a cloud mailbox.
    /// </summary>
    public virtual async Task<OutOfOfficeLocation> ReadLocationAsync(string target, ValidatedMailbox? mailbox)
    {
        if (mailbox is null)
            return OutOfOfficeLocation.Refused(ValidatedMailbox.Refusal(target));

        try
        {
            return Located(target, await GetMailboxLocationAsync(mailbox), NothingWritten);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The mailbox location of {Target} could not be read - the auto-reply change is refused", target);
            return OutOfOfficeLocation.Refused(LocationRefusal(target, ex, NothingWritten));
        }
    }

    private static OutOfOfficeLocation Located(string target, string location, string tail) => location switch
    {
        "Cloud" => OutOfOfficeLocation.ExchangeOnline,
        "OnPrem" => OutOfOfficeLocation.OnPremises,
        _ => OutOfOfficeLocation.Refused(LocationUnknown(target, tail)),
    };

    // Why a location could not be read. On-premises Exchange is asked only about a mailbox Exchange Online does not
    // hold, so when it could not be asked because this module has no credential for it, or no server is set, the
    // refusal says both: where the mailbox is not, and what is missing.
    private string LocationRefusal(string target, Exception ex, string tail)
    {
        if (ex is OnPremCredentialUnavailableException)
            return OnPremNotAsked(target, ex.Message, tail);
        if (string.IsNullOrWhiteSpace(_onPremServerUri) && ex.Message.Contains(OnPremNotConfigured, StringComparison.Ordinal))
            return OnPremNotAsked(target, OnPremNotConfigured, tail);
        return LocationReadFailure(target, ex, tail);
    }

    /// <summary>What a mailbox Exchange Online does not hold is refused with while on-premises Exchange cannot be asked.</summary>
    internal static string OnPremNotAsked(string target, string reason, string tail) =>
        $"{target} has no mailbox in Exchange Online, and on-premises Exchange could not be asked about it: {reason}. {tail}";

    /// <summary>What a read or a write is refused with when it is handed no location at all.</summary>
    internal static string LocationNotRead(string target, string tail) =>
        $"Refused: where the mailbox of {target} lives was not read. {tail}";

    // -------------------------------------------------------------------------
    // The module's own on-premises Exchange credential
    // -------------------------------------------------------------------------

    /// <summary>The module's on-premises credential lookup returned none; the message says why, with no trailing period.</summary>
    internal sealed class OnPremCredentialUnavailableException(string message) : InvalidOperationException(message);

    /// <summary>
    /// The module's on-premises Exchange credential, and why there is none when there is none. With no credential
    /// service there is nothing to say why, and it is refused as not set. Virtual for the tests.
    /// </summary>
    internal virtual async Task<ModuleCredentialLookup> LookupOnPremCredentialAsync(string purpose, CancellationToken cancellationToken)
    {
        if (_moduleCredentials is not null)
            return await _moduleCredentials.LookupCredentialsAsync(ModuleId, purpose, cancellationToken);

        _logger.LogError("Cannot retrieve credentials for {Purpose}: service has no module credential context", purpose);
        return new ModuleCredentialLookup(null, ModuleCredentialFailure.SecretIdNotSet);
    }

    /// <summary>
    /// Why the module has no on-premises credential, for a refusal: a secret ID that is not set, a module configuration
    /// that could not be read and a secret the vault returned nothing for are three different things to fix.
    /// </summary>
    internal static string OnPremCredentialUnavailable(ModuleCredentialFailure failure, string secretIdField = "DelineaSecretId") => failure switch
    {
        ModuleCredentialFailure.NotReturned =>
            $"the {secretIdField} for Out of Office is set, but Delinea returned no credential for it (the application log has its reason)",
        ModuleCredentialFailure.ConfigUnreadable =>
            $"the Out of Office module configuration could not be read, so neither could its {secretIdField} (the application log records it)",
        _ => $"Out of Office has no on-premises Exchange credential (set the {secretIdField} in its Module Config)",
    };

    // Every on-premises path of this module takes its credential here, so each refuses a lookup that returned none in
    // the words for why. The base's location read calls this too, which is how its refusal comes to say what is missing.
    protected override async Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken = default)
    {
        var lookup = await LookupOnPremCredentialAsync(purpose, cancellationToken);
        return lookup.Credentials
            ?? throw new OnPremCredentialUnavailableException(
                OnPremCredentialUnavailable(lookup.Failure, _moduleCredentials?.SecretIdFieldName ?? "DelineaSecretId"));
    }

    // The server setting, then the credential: throws, naming which is missing, before any session is opened.
    private async Task<(string username, string password, string domain)> OnPremCredentialsAsync(string purpose)
    {
        if (string.IsNullOrWhiteSpace(_onPremServerUri))
            throw new InvalidOperationException(OnPremNotConfigured);

        return await GetModuleCredentialsAsync(purpose)
            ?? throw new InvalidOperationException(OnPremCredentialsUnavailable);
    }

    // -------------------------------------------------------------------------
    // Reads
    // -------------------------------------------------------------------------

    /// <summary>
    /// The auto-reply of the mailbox the operator named, for the Check Status tab: where it lives is read first, and the
    /// settings are read from that side. A location that cannot be read is the result's error, and nothing is read.
    /// </summary>
    public async Task<OutOfOfficeResult> GetOutOfOfficeAsync(string emailAddress)
    {
        OutOfOfficeLocation location;
        try
        {
            location = Located(emailAddress, await GetMailboxLocationAsync(emailAddress), NothingRead);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The mailbox location of {Email} could not be read - its auto-reply is not read", emailAddress);
            location = OutOfOfficeLocation.Refused(LocationRefusal(emailAddress, ex, NothingRead));
        }

        return await ReadAsync(emailAddress, emailAddress, location);
    }

    /// <summary>
    /// The current auto-reply of the mailbox the write will be bound to, for the audit's previous
    /// state (aud-a2d): read by its GUID, so the state recorded is the written mailbox's and not
    /// whatever the typed string resolves to. Null when there is no mailbox - the write then
    /// refuses as well.
    /// Read from the side the location read found the mailbox on; a refused location is the result's error.
    /// </summary>
    public async Task<OutOfOfficeResult?> GetOutOfOfficeAsync(ValidatedMailbox? mailbox, OutOfOfficeLocation? location) =>
        mailbox is null ? null : await ReadAsync(mailbox.Identity, mailbox.Identity, location);

    private Task<OutOfOfficeResult> ReadAsync(string identity, string shown, OutOfOfficeLocation? location) => location?.Side switch
    {
        OutOfOfficeSide.ExchangeOnline => ReadCloudAsync(identity, shown),
        OutOfOfficeSide.OnPremises => ReadOnPremAsync(identity, shown),
        _ => Task.FromResult(new OutOfOfficeResult
        {
            EmailAddress = shown,
            State = "Unknown",
            Error = location?.Refusal ?? LocationNotRead(shown, NothingRead),
        }),
    };

    private async Task<OutOfOfficeResult> ReadCloudAsync(string identity, string shown)
    {
        // Read-only: safe to retry on a dead pooled session.
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            var result = new OutOfOfficeResult { EmailAddress = shown, State = "Unknown" };

            try
            {
                ps.AddCommand("Get-MailboxAutoReplyConfiguration")
                  .AddParameter("Identity", identity)
                  .AddParameter("ErrorAction", "Stop");
                var results = Invoke(ps, tracker);
                var config = results.FirstOrDefault();

                if (config == null)
                {
                    result.Error = $"Could not retrieve auto-reply configuration for '{shown}'.";
                    return result;
                }

                ReadConfiguration(config, result);
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                _logger.LogError(ex, "Error getting OOF status for {Email}", shown);
            }

            return result;
        }, allowRetry: true);
    }

    /// <summary>What a read is refused with when Exchange's answer carries no auto-reply state.</summary>
    internal static string StateNotReported(string shown) =>
        $"Exchange reported no auto-reply state for {shown}, so its auto-reply is not known.";

    // What Exchange reported, read the same way from either side. A state Exchange did not report is not a state:
    // the read throws, so a status check says it could not tell and a read-back confirms nothing by it.
    private static void ReadConfiguration(PSObject config, OutOfOfficeResult result)
    {
        var state = config.Properties["AutoReplyState"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(state))
            throw new InvalidOperationException(StateNotReported(result.EmailAddress));
        result.State = state;
        result.InternalMessage = config.Properties["InternalMessage"]?.Value?.ToString();
        result.ExternalMessage = config.Properties["ExternalMessage"]?.Value?.ToString();
        result.ExternalAudience = config.Properties["ExternalAudience"]?.Value?.ToString();
        // Through the one reader, not `as DateTime?`: any other type would come back as null and the tab
        // would show a Scheduled auto-reply with no window. One it cannot read is named.
        result.StartTime = ReportedTime.Read(config.Properties["StartTime"]?.Value);
        result.EndTime = ReportedTime.Read(config.Properties["EndTime"]?.Value);
    }

    /// <summary>The on-premises read, one pipeline; its <c>$Identity</c> is the argument <c>AddOnPremRead</c> sends.</summary>
    internal const string OnPremReadCommand = "Get-MailboxAutoReplyConfiguration -Identity $Identity -ErrorAction Stop";

    // The auto-reply as on-premises Exchange holds it, in a session of this module's own credential. A read that could
    // not be made is the result's error; it is never a state.
    private async Task<OutOfOfficeResult> ReadOnPremAsync(string identity, string shown)
    {
        var result = new OutOfOfficeResult { EmailAddress = shown, State = "Unknown", OnPrem = true };

        try
        {
            var creds = await OnPremCredentialsAsync("on-prem auto-reply read");

            return await ThrottledAsync(() => Task.Run(() =>
            {
                using var runspace = OpenOnPremRunspace(CancellationToken.None);
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;

                try
                {
                    ConnectOnPrem(ps, creds.username, creds.password, creds.domain);
                    ReadOnPrem(ps, ps.Runspace.SessionStateProxy.GetVariable("onpremSession"), identity, result);
                    return result;
                }
                finally
                {
                    RemoveOnPremSession(ps);
                }
            }), _onPremThrottle);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting the on-premises OOF status for {Email}", shown);
            return new OutOfOfficeResult
            {
                EmailAddress = shown,
                State = "Unknown",
                OnPrem = true,
                Error = $"The auto-reply of {shown} could not be read from on-premises Exchange: {Cause(ex)}.",
            };
        }
    }

    // One read in an open on-premises session, into <paramref name="result"/>. Throws when it cannot be made.
    private static void ReadOnPrem(PowerShell ps, object? session, string identity, OutOfOfficeResult result)
    {
        if (session is null)
            throw new InvalidOperationException("there is no on-premises Exchange session to run it in");

        AddOnPremRead(ps, session, OnPremReadCommand, identity);
        var config = Invoke(ps).FirstOrDefault()
            ?? throw new InvalidOperationException("on-premises Exchange returned no auto-reply configuration");
        ReadConfiguration(config, result);
    }

    private static string Cause(Exception ex) => ResolveFailure(ex).primary.Trim().TrimEnd('.');

    // -------------------------------------------------------------------------
    // The write
    // -------------------------------------------------------------------------

    /// <summary>
    /// Writes exactly the request the page captured before its first await (aud-a7b), to the mailbox
    /// the protected-principal check validated (aud-a2d). The positional overload this replaced let
    /// a caller assemble the arguments from live form fields at the moment of the write; the page
    /// was its only caller.
    /// The write goes to the side the location read found the mailbox on.
    /// </summary>
    /// <param name="request">What to write. Its <c>Mailbox</c> is the operator's input, used for the message only.</param>
    /// <param name="mailbox">
    /// The only identity written. A second parameter rather than a field of the request: the request
    /// is what the operator asked for, captured before any await; this is what the check found, and
    /// exists only after it. Null refuses before a connection is borrowed.
    /// </param>
    /// <param name="location">
    /// Where the mailbox lives, from <see cref="ReadLocationAsync"/>. Null, or a refusal, refuses before a connection is
    /// borrowed: a mailbox whose location was not read is not written as a cloud mailbox.
    /// </param>
    /// <param name="authority">
    /// Everything the write was allowed on, from the page that holds the operator, asked as the last thing awaited before
    /// the command is sent: in Exchange Online with the pooled connection held, again if the pool runs the write once
    /// more on a fresh connection; on-premises once the session is open. REQUIRED: none handed over, or one that throws
    /// or does not answer, refuses, and a refusal sends nothing (<see cref="OutOfOfficeWrite.RecheckRefusal"/>).
    /// </param>
    public virtual async Task<OutOfOfficeWrite> SetOutOfOfficeAsync(OutOfOfficeRequest request, ValidatedMailbox? mailbox, OutOfOfficeLocation? location,
        WriteAuthority? authority)
    {
        var (emailAddress, state, internalMessage, externalMessage, startTime, endTime, zone, _) = request;

        if (mailbox is null)
            return NotSent(ValidatedMailbox.Refusal(emailAddress));

        if (location?.Side is not { } side)
            return NotSent(location?.Refusal ?? LocationNotRead(emailAddress, NothingWritten));

        if (MessageRefusal(request) is { } messageRefusal)
            return NotSent(messageRefusal);

        // aud-a7e. The schedule is wall-clock time in the zone it was entered in, and Exchange is handed
        // the instant that names, as a DateTime of Kind Utc. It used to be handed the unzoned value,
        // which left the moment to however the Exchange session reads one (assumed, never verified
        // here: the session's own zone, UTC). Converted before a connection is borrowed, and refused
        // rather than guessed when there is no zone or the zone skips the time: this boundary does not
        // rely on the page having checked. aud-a7g: or repeats it - a time the clocks pass twice names
        // two instants, and the conversion would have picked one without asking.
        DateTime? startUtc = null, endUtc = null;
        if (state == "Scheduled")
        {
            if (zone is null)
                return NotSent(
                    $"The schedule for {emailAddress} names no time zone, so its times name no moment. Nothing was written.");

            startUtc = startTime.HasValue ? OutOfOfficeRequest.ToUtc(startTime.Value, zone) : null;
            endUtc = endTime.HasValue ? OutOfOfficeRequest.ToUtc(endTime.Value, zone) : null;
            var unnamed = startTime.HasValue && startUtc is null ? startTime
                : endTime.HasValue && endUtc is null ? endTime
                : null;
            if (unnamed is { } time)
                return NotSent(
                    $"The schedule for {emailAddress} has a time, {OutOfOfficeRequest.ClockText(time)}, that {OutOfOfficeRequest.NoInstantReason(time, zone)}. Nothing was written.");
        }

        var change = new AutoReplyChange(state, internalMessage, externalMessage, startUtc, endUtc);
        return side == OutOfOfficeSide.OnPremises
            ? await SetOnPremAsync(request, mailbox, change, authority)
            : await SetCloudAsync(emailAddress, mailbox, change, authority);
    }

    /// <summary>What the write is, as the re-check's log lines name it.</summary>
    private const string AutoReplyWrite = "an auto-reply write";

    // The re-check refused before the command was sent: nothing was sent, and the page records the refusal.
    private static OutOfOfficeWrite Refused(WriteRefusal refusal) =>
        new(PermissionResult.Fail(refusal.Message), Sent: false) { RecheckRefusal = refusal };

    /// <summary>
    /// What the page makes of a write that threw instead of answering. Each side turns the throws it can place into a
    /// result of its own - not sent, or outcome unknown - so one that still leaves is not known to have come before the
    /// command was sent: its outcome is unknown, never "nothing was written" and never a plain failure.
    /// </summary>
    internal static OutOfOfficeWrite Threw(string shown, Exception ex) =>
        new(NotConfirmed($"Whether the auto-reply of {shown} was changed could not be confirmed: {Cause(ex)}. {CheckBeforeRetry}"), Sent: null);

    private static OutOfOfficeWrite NotSent(string refusal) => new(PermissionResult.Fail(refusal), Sent: false);

    private static string Written(string shown, string state, string where) => state == "Disabled"
        ? $"Auto-reply disabled for {shown}{where}."
        : $"Auto-reply set to {state} for {shown}{where}.";

    // The Exchange Online write. Single-write (Set-MailboxAutoReplyConfiguration): safe to retry on a dead session.
    // What is known of a write that did not succeed is said: a throw before the command was sent - the pool refusing
    // or failing the borrow - wrote nothing; Exchange's own refusal is a failed change; and a command whose answer was
    // lost once it was sent, by the shared rule for a lost answer, leaves the outcome unknown.
    // The authorization re-check is asked with the pooled connection held, before each attempt's command is built - the
    // pool's retry asks again - and a refusal ends the attempt with nothing sent on it.
    private async Task<OutOfOfficeWrite> SetCloudAsync(string shown, ValidatedMailbox mailbox, AutoReplyChange change, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission();
        // On any attempt: what a later attempt answers - a refusal of the operator, or Exchange's - does not make a change
        // whose answer was lost one that was not made. Only a later attempt that is confirmed settles it.
        var anAnswerWasLost = false;
        var recheck = new CommandRecheck(authority, _logger, AutoReplyWrite);
        PermissionResult result;
        try
        {
            result = await submission.TrackAsync(() => RunAsync((ps, tracker) =>
            {
                anAnswerWasLost = false;
                ps.AddCommand("Set-MailboxAutoReplyConfiguration")
                  .AddParameter("Identity", mailbox.Identity);
                foreach (var (name, value) in change.Parameters())
                    ps.AddParameter(name, value);
                ps.AddParameter("ErrorAction", "Stop");

                submission.Submitting();
                try
                {
                    Invoke(ps, tracker);
                }
                catch (Exception ex) when (OutcomeUnknown(ex, tracker))
                {
                    anAnswerWasLost = true;
                    throw;
                }
            }, () => (Written(shown, change.State, ""), (string?)null), allowRetry: true, beforeFirstCommand: recheck));
        }
        catch (PermissionWriteNotSubmittedException ex)
        {
            _logger.LogError(ex, "The auto-reply write for {Target} was not sent", shown);
            return NotSent($"The auto-reply of {shown} was not changed: {Cause(ex.InnerException ?? ex)}. {NothingWritten}");
        }

        // The last attempt's re-check refused, before its command was built: that attempt sent nothing. The refusal is the
        // outcome - unless an earlier attempt's answer was lost, when what that attempt did is still not known. The pool
        // runs the write again only on the pre-flight error, which a lost answer is not; it is reached when the shared
        // failure log throws in the pre-flight error's words, replacing the attempt's own error.
        if (recheck.Refusal is { } refusal)
        {
            if (!anAnswerWasLost)
                return Refused(refusal);

            return new OutOfOfficeWrite(NotConfirmed(
                $"Whether the auto-reply of {shown} was changed could not be confirmed: an attempt was sent and its answer was lost, "
                + $"and the attempt made again was refused ({refusal.Message.Replace(" " + NothingWritten, "", StringComparison.Ordinal).Trim().TrimEnd('.')}). {CheckBeforeRetry}"),
                Sent: true);
        }

        if (result.Success || !anAnswerWasLost)
            return new OutOfOfficeWrite(result, Sent: submission.Submitted);

        return new OutOfOfficeWrite(NotConfirmed(
            $"Whether the auto-reply of {shown} was changed could not be confirmed: {result.Message.Trim().TrimEnd('.')}. {CheckBeforeRetry}"), Sent: true);
    }

    /// <summary>
    /// The on-premises write as one pipeline for the no-language endpoint: <c>-Identity</c> and then each parameter the
    /// change sends, every value an argument. The names are this file's own; nothing an operator typed is in the script.
    /// </summary>
    internal static string OnPremSetScript(IEnumerable<string> parameterNames)
    {
        var names = new[] { "Identity" }.Concat(parameterNames).ToList();
        return $"param({string.Join(", ", names.Select(name => "$" + name))}) Set-MailboxAutoReplyConfiguration "
            + $"{string.Join(" ", names.Select(name => $"-{name} ${name}"))} -ErrorAction Stop";
    }

    // The on-premises write: bound to the validated mailbox's GUID, in a session of this module's own credential, and
    // read back in the same session. Success only when the read-back shows what was sent. Never throws: a failure
    // before the command is sent wrote nothing; from the send on, a failure that is not Exchange's own answer leaves
    // the outcome unknown. The authorization re-check is asked once the session is open and the command built, and the
    // command is issued by the thread that claims the write (AuthorizationRecheck.SendOnPoolAsync); a refusal sends nothing.
    private async Task<OutOfOfficeWrite> SetOnPremAsync(OutOfOfficeRequest request, ValidatedMailbox mailbox, AutoReplyChange change,
        WriteAuthority? authority)
    {
        var shown = request.Mailbox;
        var submission = new PermissionWriteSubmission();
        try
        {
            var creds = await OnPremCredentialsAsync("on-prem auto-reply change");

            return await ThrottledAsync(() => Task.Run(async () =>
            {
                using var runspace = OpenOnPremRunspace(CancellationToken.None);
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;

                try
                {
                    ConnectOnPrem(ps, creds.username, creds.password, creds.domain);
                    var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession")
                        ?? throw new InvalidOperationException("there is no on-premises Exchange session to run it in");

                    var parameters = change.Parameters().ToList();
                    AddOnPremWrite(ps, session, OnPremSetScript(parameters.Select(parameter => parameter.Name)),
                        [mailbox.Identity, .. parameters.Select(parameter => parameter.Value)]);

                    var command = new ConnectionErrorTracker();
                    // The command's outcome when it failed; null when Exchange took it, and the read-back below decides.
                    var sent = await AuthorizationRecheck.SendOnPoolAsync<OutOfOfficeWrite?>(authority, _logger, AutoReplyWrite, () =>
                    {
                        submission.Submitting();
                        try
                        {
                            Invoke(ps, command);
                            return null;
                        }
                        catch (Exception ex)
                        {
                            // Exchange's refusal is a failed change; a session that broke once the command was sent leaves it unknown.
                            _logger.LogWarning(ex, "The on-premises auto-reply write for {Target} failed", shown);
                            return new OutOfOfficeWrite(OutcomeUnknown(ex, command)
                                ? NotConfirmed($"Whether the auto-reply of {shown} (on-premises) was changed could not be confirmed: {Cause(ex)}. {CheckBeforeRetry}")
                                : PermissionResult.Fail($"Failed to change the auto-reply of {shown} (on-premises): {Cause(ex)}."), Sent: true);
                        }
                    });
                    if (sent.Refusal is { } refusal)
                        return Refused(refusal);
                    if (sent.Result is { } failed)
                        return failed;

                    var readBack = new OutOfOfficeResult { EmailAddress = shown, State = "Unknown", OnPrem = true };
                    try
                    {
                        ReadOnPrem(ps, session, mailbox.Identity, readBack);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "The on-premises auto-reply of {Target} could not be read back after the write", shown);
                        return new OutOfOfficeWrite(NotConfirmed(
                            $"On-premises Exchange accepted the auto-reply change for {shown}, but it could not be read back to confirm it: {Cause(ex)}. {CheckBeforeRetry}"), Sent: true);
                    }

                    return ReadBackOutcome(request, change, readBack);
                }
                finally
                {
                    RemoveOnPremSession(ps);
                }
            }), _onPremThrottle);
        }
        catch (Exception ex) when (!submission.Submitted)
        {
            _logger.LogError(ex, "The on-premises auto-reply write for {Target} was not sent", shown);
            return NotSent($"{shown} is an on-premises mailbox, and its auto-reply was not changed: {Cause(ex)}. {NothingWritten}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The on-premises auto-reply write for {Target} failed after it was sent", shown);
            return new OutOfOfficeWrite(NotConfirmed(
                $"Whether the auto-reply of {shown} (on-premises) was changed could not be confirmed: {Cause(ex)}. {CheckBeforeRetry}"), Sent: true);
        }
    }

    private const string CheckBeforeRetry = "Check its auto-reply before trying again.";

    // An on-premises write whose outcome is unknown: not a success and not a known failure.
    private static PermissionResult NotConfirmed(string message) =>
        new() { Success = false, Message = message, UnconfirmedRights = [AutoReplyRight] };

    /// <summary>What the administrator mail's action ends with for a change that is in place with a difference, as a partial change's does.</summary>
    internal const string PartialSuffix = "_PARTIAL";

    // What the read-back makes of a write Exchange accepted. Every setting the write sent is compared, not only the
    // first that differs. All in place as asked: success. Something in place that is not what was asked: the change
    // was written and is in place with a difference - never a success, and never a change that was not made; the
    // result says what is in place. Nothing differing but a time that cannot be compared: the outcome is unknown.
    private static OutOfOfficeWrite ReadBackOutcome(OutOfOfficeRequest request, AutoReplyChange change, OutOfOfficeResult readBack)
    {
        var shown = request.Mailbox;
        var findings = CompareReadBack(change, readBack);
        var differing = findings.Where(finding => finding.Verdict == ReadBackVerdict.Differs).ToList();
        var notComparable = findings.Where(finding => finding.Verdict == ReadBackVerdict.NotComparable).ToList();
        if (differing.Count == 0 && notComparable.Count == 0)
            return new OutOfOfficeWrite(new PermissionResult { Success = true, Message = Written(shown, change.State, " (on-premises)") }, Sent: true);

        var asAsked = findings.Where(finding => finding.Verdict == ReadBackVerdict.AsAsked).ToList();
        var inPlace = $"The auto-reply in place is {readBack.State}."
            + (differing.Count > 0 ? $" Not as asked: {Listed(differing)}." : "")
            + (notComparable.Count > 0 ? $" Could not be compared: {Listed(notComparable)}." : "")
            + (asAsked.Count > 0 ? $" As asked: {Listed(asAsked)}." : "");

        if (differing.Count == 0)
        {
            return new OutOfOfficeWrite(NotConfirmed(
                $"On-premises Exchange accepted the auto-reply change for {shown}, but it could not be confirmed. {inPlace} {CheckBeforeRetry}"), Sent: true);
        }

        // The mailbox owner is affected when the auto-reply is in the state asked for: it is replying, or has stopped,
        // as the administrator asked. The notice then describes what is in place. With another state in place there is
        // nothing a notice of this change could truthfully say.
        var ownerNotice = asAsked.Any(finding => finding.Setting == "AutoReplyState") ? InPlaceNotice(request, readBack) : null;
        var owner = ownerNotice is null
            ? "No notice is sent to the mailbox owner: the state in place is not the one asked for."
            : "The mailbox owner is sent the notice for what is in place.";

        return new OutOfOfficeWrite(new PermissionResult
        {
            Success = false,
            AppliedRights = [AutoReplyRight],
            Message = $"Partial: on-premises Exchange accepted the auto-reply change for {shown}, but what is in place is not what was asked. {inPlace} {CheckBeforeRetry} {owner}",
        }, Sent: true)
        {
            InPlace = new AutoReplyInPlace(readBack.State, asAsked.Select(finding => finding.Setting).ToList(),
                differing.Concat(notComparable).Select(finding => finding.Setting).ToList()),
            OwnerNotice = ownerNotice,
        };
    }

    private static string Listed(IEnumerable<ReadBackFinding> findings) => string.Join("; ", findings.Select(finding => finding.Words));

    // The owner's notice for a change in place with a difference: the state asked for, which is the state in place,
    // and for a schedule the window read back when both of its times name an instant - never the window asked for,
    // which is not what is in place. A window that cannot be stated is left out.
    private static OutOfOfficeRequest InPlaceNotice(OutOfOfficeRequest request, OutOfOfficeResult readBack)
    {
        if (request.State != "Scheduled")
            return request;

        return Instant(readBack.StartTime) is { } start && Instant(readBack.EndTime) is { } end
            ? request with { StartTime = start, EndTime = end, ScheduleZone = TimeZoneInfo.Utc }
            : request with { StartTime = null, EndTime = null, ScheduleZone = null };
    }

    private static DateTime? Instant(ReportedTime? reported) =>
        reported?.Time is { Kind: DateTimeKind.Utc } time ? DateTime.SpecifyKind(time, DateTimeKind.Unspecified) : null;

    /// <summary>
    /// The extras of a change that is in place with a difference, in the shape a partial outcome is recorded in: the
    /// outcome, the state in place, and the settings in place as asked and the ones that are not. Nothing for any other
    /// outcome.
    /// </summary>
    internal static void RecordInPlace(Dictionary<string, object?> extra, AutoReplyInPlace? inPlace)
    {
        if (inPlace is null)
            return;

        extra["outcome"] = "Partial";
        extra["stateInPlace"] = inPlace.State;
        extra["stepsDone"] = inPlace.AsAsked.ToArray();
        extra["stepsDiffering"] = inPlace.NotAsAsked.ToArray();
    }

    /// <summary>
    /// What a read-back shows of each setting the write sent, in the order sent: the state, each message sent and, for a
    /// schedule, both instants - each in place as asked, in place and different, or not comparable (a time reported with
    /// no time zone, or in a form this app cannot read, is neither the time sent nor another one).
    /// </summary>
    internal static IReadOnlyList<ReadBackFinding> CompareReadBack(AutoReplyChange change, OutOfOfficeResult readBack)
    {
        var findings = new List<ReadBackFinding>();
        foreach (var (name, value) in change.Parameters())
        {
            findings.Add(name switch
            {
                "AutoReplyState" => string.Equals(readBack.State, change.State, StringComparison.OrdinalIgnoreCase)
                    ? new ReadBackFinding(name, "the state", ReadBackVerdict.AsAsked)
                    : new ReadBackFinding(name, $"the state ({readBack.State} in place, {change.State} asked)", ReadBackVerdict.Differs),
                "InternalMessage" => MessageFinding(name, "the internal message", (string)value, readBack.InternalMessage),
                "ExternalMessage" => MessageFinding(name, "the external message", (string)value, readBack.ExternalMessage),
                "StartTime" => TimeFinding(name, "the start time", (DateTime)value, readBack.StartTime),
                _ => TimeFinding(name, "the end time", (DateTime)value, readBack.EndTime),
            });
        }

        return findings;
    }

    // A message is the text a recipient reads: what was sent and what is stored are each reduced to it and compared.
    private static ReadBackFinding MessageFinding(string setting, string words, string sent, string? stored)
    {
        var inPlace = VisibleText(stored);
        if (inPlace == VisibleText(sent))
            return new ReadBackFinding(setting, words, ReadBackVerdict.AsAsked);

        return new ReadBackFinding(setting, inPlace.Length == 0 ? $"{words} (none is in place)" : $"{words} (another text is in place)",
            ReadBackVerdict.Differs);
    }

    // A schedule is entered to the minute and may be kept to the second, so a time within a minute of the one sent is
    // that time; a time read in the wrong zone is out by a quarter of an hour at the least.
    private static ReadBackFinding TimeFinding(string setting, string words, DateTime sentUtc, ReportedTime? reported)
    {
        var asked = OutOfOfficeRequest.ClockText(sentUtc);
        if (reported is null)
            return new ReadBackFinding(setting, $"{words} (none in place, {asked} UTC asked)", ReadBackVerdict.Differs);
        if (reported.Time is not { } time)
            return new ReadBackFinding(setting, $"{words} (in place {reported.Show(_ => "")}; {asked} UTC asked)", ReadBackVerdict.NotComparable);
        if (time.Kind != DateTimeKind.Utc)
        {
            return new ReadBackFinding(setting, $"{words} ({OutOfOfficeRequest.ClockText(time)} with no time zone in place; {asked} UTC asked)",
                ReadBackVerdict.NotComparable);
        }

        return (time - sentUtc).Duration() >= TimeSpan.FromMinutes(1)
            ? new ReadBackFinding(setting, $"{words} ({OutOfOfficeRequest.ClockText(time)} UTC in place, {asked} UTC asked)", ReadBackVerdict.Differs)
            : new ReadBackFinding(setting, words, ReadBackVerdict.AsAsked);
    }
    /// <summary>
    /// The text of an auto-reply message as a recipient reads it. Exchange takes a message as HTML and keeps it as an
    /// HTML document, so both what was sent and what is stored are reduced the same way: the document's body, without
    /// what is never shown (comments, the head, styles, scripts), its markup taken out, and only then its entities
    /// decoded - so an entity that spells a bracket stays text. Runs of white space become one space, or, for the Check
    /// Status tab, lines are kept (<paramref name="keepLineBreaks"/>).
    /// </summary>
    /// <remarks>
    /// Markup is what HTML reads as markup: an angle bracket followed by a letter (or a slash and a letter) up to the
    /// next closing bracket, with no opening bracket in between. A bracket followed by anything else - "&lt;3pm",
    /// "x &lt; y" - is text and is never paired with a later closing bracket. Formatting is not text: bold and plain
    /// read the same here.
    /// </remarks>
    public static string VisibleText(string? html, bool keepLineBreaks = false)
    {
        if (string.IsNullOrEmpty(html))
            return "";

        var text = NeverShown.Replace(BodyContent(html), " ");
        text = Markup.Replace(text, tag => !BreakingTags.Contains(tag.Groups[1].Value) ? "" : keepLineBreaks ? "\n" : " ");
        text = WebUtility.HtmlDecode(text);

        if (!keepLineBreaks)
            return Regex.Replace(text, @"\s+", " ").Trim();

        text = Regex.Replace(text.Replace("\r\n", "\n").Replace('\r', '\n'), @"[^\S\n]+", " ");
        return Regex.Replace(Regex.Replace(text, @" ?\n ?", "\n"), @"\n{3,}", "\n\n").Trim();
    }

    /// <summary>
    /// Why a request's messages may not be sent, or null when they may. Turning the auto-reply on needs an internal
    /// message a recipient can read, and an external message that was typed must be one too: Exchange takes a message as
    /// HTML, so one that is only markup, entities or white space would reply with nothing visible. The page asks before
    /// anything is read, and the write asks again.
    /// </summary>
    internal static string? MessageRefusal(OutOfOfficeRequest request)
    {
        if (request.State == "Disabled")
            return null;

        if (VisibleText(request.InternalMessage).Length == 0)
        {
            return string.IsNullOrWhiteSpace(request.InternalMessage)
                ? $"An internal message is required to turn the auto-reply on. {NothingWritten}"
                : NoVisibleText("internal");
        }

        return !string.IsNullOrWhiteSpace(request.ExternalMessage) && VisibleText(request.ExternalMessage).Length == 0
            ? NoVisibleText("external")
            : null;
    }

    /// <summary>
    /// What a change that turned the auto-reply on says of the external reply, or null for a Disable. A blank External
    /// box sends no external message, so the one the mailbox holds stays; and who gets an external message is the
    /// mailbox's external audience, which this module reads - here from the read made before the write - and never
    /// changes.
    /// </summary>
    internal static string? ExternalNote(OutOfOfficeRequest request, OutOfOfficeResult? before)
    {
        if (request.State == "Disabled")
            return null;

        if (string.IsNullOrWhiteSpace(request.ExternalMessage))
            return "No external message was sent: the mailbox's existing external message and external audience stay as they are.";

        var audience = before is { Error: null } ? before.ExternalAudience?.Trim() : null;
        return audience?.ToLowerInvariant() switch
        {
            "none" => "External senders will get no reply: the mailbox's external audience is None, and this page does not change it.",
            "known" => "The external message goes only to senders in the owner's contacts: the mailbox's external audience is Known, and this page does not change it.",
            "all" => "The external message goes to all external senders: the mailbox's external audience is All.",
            null or "" => "Whether external senders get the external message follows the mailbox's external audience, which was not read and is not changed here.",
            _ => $"Whether external senders get the external message follows the mailbox's external audience, which is {audience} and is not changed here.",
        };
    }

    private static string NoVisibleText(string which) =>
        $"The {which} message has no visible text: Exchange takes a message as HTML, and this one is only markup, entities or white space, so the reply would be blank. {NothingWritten}";

    // What lies between the document's body tags, or all of it when it has none - a message as typed has none.
    private static string BodyContent(string html)
    {
        var open = BodyOpen.Match(html);
        if (!open.Success)
            return html;

        var start = open.Index + open.Length;
        var close = BodyClose.Match(html);
        return close.Success && close.Index >= start ? html[start..close.Index] : html[start..];
    }

    private static readonly Regex BodyOpen = new(@"<body\b[^<>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BodyClose = new(@"</body\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft);

    private static readonly Regex NeverShown = new(@"<!--.*?-->|<(head|style|script|title)\b[^<>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex Markup = new(@"</?([A-Za-z][A-Za-z0-9]*)\b[^<>]*>|<[!?][^<>]*>", RegexOptions.CultureInvariant);

    // The tags that end a line or a block: where one stood, the words on either side are apart.
    private static readonly HashSet<string> BreakingTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "p", "div", "li", "ul", "ol", "table", "thead", "tbody", "tr", "td", "th", "h1", "h2", "h3", "h4", "h5", "h6",
        "hr", "blockquote", "pre", "section", "article", "header", "footer", "html", "body",
    };
}

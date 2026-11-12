using System.Collections.ObjectModel;
using System.Globalization;
using System.Management.Automation;
using System.Text;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public class MessageTraceService : ExchangeServiceBase, Jobs.IMessageTraceDetailSource
{
    public MessageTraceService(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<MessageTraceService> logger, IConfiguration config, ModuleCredentialService moduleCredentials, OperationTraceService operationTrace)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "", moduleCredentials, "MessageTrace", operationTrace) { }

    /// <param name="cancellationToken">
    /// kd-59. The page's activity token, for the on-premises half's credential fetch (kd-37's seam): a cancel during that read
    /// stops it, and comes out of here as a cancellation - the operator's, not a backend that failed - once the cloud half has
    /// ended. No cloud read takes the token (kd-58), but a search of more than one window looks at it between windows (kd-73),
    /// so a cancel ends the cloud half with the window under way and comes out here as the operator's too. A cancellation the
    /// token did not cause is a backend that failed, as before.
    /// </param>
    public async Task<MessageTraceResponse> GetMessageTraceAsync(string? sender, string? recipient, DateTime startDate, DateTime endDate, string? subjectFilter, string? messageId = null, CancellationToken cancellationToken = default)
    {
        // The cloud query is CHUNKED; the on-prem one is not. Get-MessageTraceV2 refuses a window
        // wider than 10 days (measured 2026-08-06: 10 accepted, 11 returns a 400), while
        // Get-MessageTrackingLog has no such limit - so chunking both would issue N pointless
        // on-prem queries and risk duplicating on-prem rows.
        var responses = await Task.WhenAll(
            RunMessageTraceBackendAsync(() => GetChunkedCloudMessageTraceAsync(sender, recipient, startDate, endDate, subjectFilter, messageId, cancellationToken), "Exchange Online", cancellationToken),
            RunMessageTraceBackendAsync(() => GetOnPremMessageTraceAsync(sender, recipient, startDate, endDate, subjectFilter, messageId, cancellationToken), "On-prem", cancellationToken));

        var merged = new MessageTraceResponse();
        var backendNames = new[] { "Exchange Online", "On-prem" };

        for (var i = 0; i < responses.Length; i++)
        {
            var partial = responses[i];
            merged.Results.AddRange(partial.Results);
            if (partial.Truncated)
                merged.Truncated = true;

            if (!string.IsNullOrWhiteSpace(partial.Error))
            {
                // A FAILED backend is not an EMPTY one, and the difference is invisible in a merged
                // table. When cloud fails and on-prem succeeds, the operator gets a plausible list
                // that is missing every cloud message, with the reason in a warning banner above
                // it - partial success presented as success (Known Failure Class #2). Prefixing the
                // backend name is the minimum honesty: the warning must say WHICH half of the
                // answer is absent, not merely that something went wrong.
                merged.FailedBackends.Add(backendNames[i]);
                merged.Warnings.Add(
                    $"{backendNames[i]} results are MISSING from this list: {partial.Error}");
            }

            merged.Warnings.AddRange(partial.Warnings);
        }

        merged.Results = merged.Results
            .OrderByDescending(r => r.Received)
            .Take(MessageTraceResponse.MaxResults)
            .ToList();
        merged.TotalAvailable = merged.Results.Count;
        if (merged.Results.Count >= MessageTraceResponse.MaxResults)
            merged.Truncated = true;

        if (merged.Results.Count == 0 && merged.Warnings.Count > 0)
            merged.Error = string.Join(" | ", merged.Warnings.Distinct(StringComparer.OrdinalIgnoreCase));

        return merged;
    }

    // Start-HistoricalSearch is deliberately NOT wrapped here any more.
    //
    // It was the only route to data older than the 90-day retention window, but it cannot deliver
    // a report inside this app: measured 2026-08-05, Get-HistoricalSearch returns only a FileUrl on
    // admin.protection.outlook.com, and fetching that with the app's certificate identity follows a
    // 302 chain to an interactive sign-in page. The operators this module exists for are the ones
    // without cloud admin accounts, so the emailed report was unreachable for exactly them.
    //
    // Keeping the method dead invited a caller, and one appeared: the page routed every range wider
    // than 9 days to it and told the operator to wait for an email, while the chunked in-app search
    // sat unused. See docs/MessageTraceHistoricalRetirement-Plan.md.

    // -------------------------------------------------------------------------
    // Per-message delivery detail (the full per-hop trail for one message)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Fetch the full per-hop delivery trail for a single <paramref name="message"/>. Routes by
    /// <see cref="MessageTraceResult.Backend"/>: on-prem re-runs Get-MessageTrackingLog scoped to
    /// the one message with the reason fields and NO collapse (every event row, ordered by
    /// timestamp); cloud calls Get-MessageTraceDetailV2 keyed by MessageTraceId + RecipientAddress.
    /// Fail-soft: any failure sets <see cref="MessageTraceDetail.Error"/> with empty
    /// <see cref="MessageTraceDetail.Events"/>; it never throws. A cloud message aged out of the
    /// trace window returns empty events with an explanatory message, not an exception. The live
    /// PowerShell paths run through the sealed connection pool / on-prem runspace and are
    /// manual-validation-only; the routing and mapping seams below are unit-covered.
    /// </summary>
    public async Task<MessageTraceDetail> GetMessageDetailAsync(MessageTraceResult message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Outer fail-soft guard through a pure seam: the inner catches only cover failures once
        // the pooled delegate / on-prem Task.Run body is running. EXO borrow/config/pool/connect
        // and throttle-timeout failures throw before that point; RunDetailBackendAsync converts
        // any such throw to a fail-soft detail so the caller never sees an exception (mirrors the
        // summary path's RunMessageTraceBackendAsync wrapper).
        return await RunDetailBackendAsync(
            message,
            () => ClassifyDetailBackend(message.Backend) switch
            {
                DetailBackend.OnPrem => GetOnPremMessageDetailAsync(message, ct),
                DetailBackend.Cloud => GetCloudMessageDetailAsync(message, ct), // kd-58 A10: the cloud read takes the caller's token too
                _ => Task.FromResult(UnknownBackendDetail(message))
            },
            ex => _logger.LogError(ex, "Message delivery detail failed before returning a result for {MessageId}", message.MessageId),
            ct);
    }

    // Pure outer fail-soft guard, extracted so it is unit-testable without a live pool / on-prem
    // runspace (pool-backed services cannot be unit-hosted; mirrors RunWithRetryCoreAsync). Any
    // throw from the backend query - including EXO borrow/config/pool/connect and on-prem
    // throttle-timeout failures that occur before the inner catches run - becomes a fail-soft
    // detail with Error set and Events empty. GetMessageDetailAsync therefore never throws.
    // kd-59: a cancellation of the caller's own token is one of those throws, and the detail says
    // so (Cancelled) - the page files it as the operator's cancel; the job reads the error as before.
    internal static async Task<MessageTraceDetail> RunDetailBackendAsync(
        MessageTraceResult message,
        Func<Task<MessageTraceDetail>> query,
        Action<Exception>? onError = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await query();
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return new MessageTraceDetail
            {
                Summary = message,
                Error = $"Delivery detail failed: {ex.Message}",
                Cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested,
            };
        }
    }

    internal enum DetailBackend { OnPrem, Cloud, Unknown }

    internal static DetailBackend ClassifyDetailBackend(string? backend) => backend switch
    {
        "OnPrem" => DetailBackend.OnPrem,
        "ExchangeOnline" => DetailBackend.Cloud,
        _ => DetailBackend.Unknown
    };

    internal static MessageTraceDetail UnknownBackendDetail(MessageTraceResult message) => new()
    {
        Summary = message,
        Error = $"Cannot fetch delivery detail: unrecognized backend '{message.Backend}'."
    };

    // kd-58 A10 (E3). The caller's cancel ends the read at its wait for a connection or before its one command; its catches
    // let that cancel through, and RunDetailBackendAsync files the detail Cancelled (kd-59).
    private async Task<MessageTraceDetail> GetCloudMessageDetailAsync(MessageTraceResult message, CancellationToken cancellationToken)
    {
        // Read-only single query: safe to retry on a dead pooled session.
        return await RunPooledReadAsync((ps, tracker) =>
        {
            try
            {
                ps.AddCommand("Get-MessageTraceDetailV2")
                  .AddParameter("MessageTraceId", message.MessageTraceId)
                  .AddParameter("RecipientAddress", message.RecipientAddress)
                  .AddParameter("ErrorAction", "Stop");

                var events = Invoke(ps, tracker);
                return BuildCloudDetail(message, events);
            }
            catch (Exception ex) when (IsOutdatedModuleError(ex))
            {
                _logger.LogError(ex, "Get-MessageTraceDetailV2 not available - ExchangeOnlineManagement module may be outdated");
                return new MessageTraceDetail
                {
                    Summary = message,
                    Error = "Get-MessageTraceDetailV2 requires ExchangeOnlineManagement 3.7.0 or later. Please update the module."
                };
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && tracker.ReadCancellation.IsCancellationRequested)) // kd-58 A10: the caller's cancel is no failed read
            {
                _logger.LogError(ex, "Error fetching Exchange Online message trace detail for {MessageTraceId}", message.MessageTraceId);
                return new MessageTraceDetail
                {
                    Summary = message,
                    Error = $"Exchange Online trace detail failed: {ex.Message}"
                };
            }
        }, cancellationToken, allowRetry: true);
    }

    private async Task<MessageTraceDetail> GetOnPremMessageDetailAsync(MessageTraceResult message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_onPremServerUri))
            return new MessageTraceDetail { Summary = message, Error = "On-prem delivery detail unavailable: OnPremExchange:ServerUri is not configured." };

        var creds = await GetModuleCredentialsAsync("on-prem message tracking detail", ct); // kd-59: the token this method already held, now to the vault
        if (creds is null)
            return new MessageTraceDetail { Summary = message, Error = "On-prem delivery detail unavailable: credentials could not be retrieved from Delinea." };

        return await ThrottledAsync(() => Task.Run(() =>
        {
            using var runspace = OpenOnPremRunspace(ct); // kd-58 A10 (E7): a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: ct); // kd-58 A10 (E7): before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                var server = string.IsNullOrWhiteSpace(message.Server) ? null : message.Server;
                ct.ThrowIfCancellationRequested(); // kd-58 A10 (E7): a look before the read
                var tracking = InvokeOnPremMessageDetailQuery(ps, session, server, message);
                return BuildOnPremDetail(message, tracking);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested)) // kd-58 A10: the caller's cancel is no failed read
            {
                _logger.LogError(ex, "Error fetching on-prem message tracking detail for {MessageId}", message.MessageId);
                return new MessageTraceDetail { Summary = message, Error = $"On-prem delivery detail failed: {ex.Message}" };
            }
            finally
            {
                RemoveOnPremSession(ps);
            }
        }, ct), _onPremThrottle, ct); // kd-58 A10 (E7): the wait for one of the server's two slots takes the token
    }

    // Detail query: scoped to the one message, with the reason fields Select-Object drops for the
    // summary list (Source, SourceContext, RecipientStatus), and NO collapse - every event row is
    // returned so the trail is intact. Narrow time window around the summary timestamp keeps it cheap.
    private static Collection<PSObject> InvokeOnPremMessageDetailQuery(PowerShell ps, object? session, string? server, MessageTraceResult message)
    {
        if (session is null)
            return new Collection<PSObject>();

        var hasTimestamp = message.Received != DateTime.MinValue;
        var start = hasTimestamp ? message.Received.AddMinutes(-5) : DateTime.Now.AddDays(-7);
        var end = hasTimestamp ? message.Received.AddMinutes(5) : DateTime.Now;

        var command = new StringBuilder();
        command.Append("Get-MessageTrackingLog");
        command.Append(" -Start ").Append(PowerShellLiteral(start));
        command.Append(" -End ").Append(PowerShellLiteral(end));
        command.Append(" -ResultSize ").Append(MessageTraceResponse.MaxResults.ToString(CultureInfo.InvariantCulture));
        command.Append(" -ErrorAction SilentlyContinue");
        AddMessageTrackingParameter(command, "Server", server);
        AddMessageTrackingParameter(command, "MessageId", message.MessageId);
        command.Append(" | Select-Object Timestamp,EventId,Source,SourceContext,RecipientStatus,Recipients,MessageId,MessageSubject,ServerHostname");

        var script = ScriptBlock.Create(command.ToString());
        ps.AddCommand("Invoke-Command")
          .AddParameter("Session", session)
          .AddParameter("ScriptBlock", script);

        return InvokeOptional(ps);
    }

    // Map the on-prem tracking rows for one message into the delivery trail. NO collapse: every row
    // is preserved (contrast the summary path's GroupBy(...).First()), ordered by timestamp, with the
    // reason fields carried through (Source; SourceContext + RecipientStatus joined into Detail).
    internal static MessageTraceDetail BuildOnPremDetail(MessageTraceResult summary, IEnumerable<PSObject> tracking)
    {
        var detail = new MessageTraceDetail
        {
            Summary = summary,
            Events = MapOnPremDetailEvents(tracking, summary.MessageId)
        };
        if (detail.Events.Count == 0)
            detail.Error = "No delivery events were found for this message in the on-prem tracking log.";
        return detail;
    }

    internal static List<MessageTraceDetailEvent> MapOnPremDetailEvents(IEnumerable<PSObject> tracking, string? messageIdFilter)
    {
        var normalized = NormalizeMessageId(messageIdFilter);
        var events = new List<MessageTraceDetailEvent>();
        foreach (var item in tracking)
        {
            // Null pipeline element: skip the row rather than crash the whole mapping.
            if (item is null)
                continue;

            if (!MessageIdMatches(GetPropertyString(item, "MessageId"), normalized))
                continue;

            var sourceContext = GetPropertyString(item, "SourceContext");
            var recipientStatus = GetPropertyString(item, "RecipientStatus");
            var reason = string.Join(" | ", new[] { sourceContext, recipientStatus }
                .Where(s => !string.IsNullOrWhiteSpace(s)));

            events.Add(new MessageTraceDetailEvent
            {
                Date = GetPropertyDate(item, "Timestamp"),
                Event = GetPropertyString(item, "EventId"),
                Action = string.Empty,
                Detail = reason,
                Source = GetPropertyString(item, "Source")
            });
        }
        return events.OrderBy(e => e.Date).ToList();
    }

    internal static MessageTraceDetail BuildCloudDetail(MessageTraceResult summary, IEnumerable<PSObject> events)
    {
        var detail = new MessageTraceDetail
        {
            Summary = summary,
            Events = MapCloudDetailEvents(events)
        };
        if (detail.Events.Count == 0)
            detail.Error = "No delivery detail is available for this message; it may have aged out of the trace window.";
        return detail;
    }

    internal static List<MessageTraceDetailEvent> MapCloudDetailEvents(IEnumerable<PSObject> events)
    {
        var mapped = new List<MessageTraceDetailEvent>();
        foreach (var evt in events)
        {
            // Null pipeline element: skip the row rather than crash the whole mapping.
            if (evt is null)
                continue;

            mapped.Add(new MessageTraceDetailEvent
            {
                Date = GetPropertyDate(evt, "Date"),
                Event = GetPropertyString(evt, "Event"),
                Action = GetPropertyString(evt, "Action"),
                Detail = GetPropertyString(evt, "Detail", "Data"),
                Source = string.Empty
            });
        }
        return mapped.OrderBy(e => e.Date).ToList();
    }

    // The outdated-module signature shared by the summary and detail cloud paths: the V2 cmdlet is
    // absent on ExchangeOnlineManagement < 3.7.0, surfacing as a "not recognized" command error.
    internal static bool IsOutdatedModuleError(Exception ex) =>
        ex.Message.Contains("not recognized", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("is not recognized", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("CommandNotFoundException", StringComparison.OrdinalIgnoreCase);

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs the cloud trace across as many <=10-day windows as the requested range needs, and
    /// concatenates the results.
    /// </summary>
    /// <remarks>
    /// Sequential, not parallel: all EXO work funnels through one 5-slot pool, and nine
    /// simultaneous chunks would fight for slots and invite throttling. Measured cost of the worst
    /// case - a full 90-day scoped search, nine windows - is about 10 seconds.
    ///
    /// **A failed window fails the whole search.** Returning eight windows of nine as though the
    /// answer were complete is a wrong answer presented as a right one (Known Failure Class #2),
    /// and unlike a missing BACKEND, a missing window is invisible in the result: the rows either
    /// side of the hole look continuous.
    ///
    /// Windows are emitted newest-first, so a result cap consumed part-way through drops the
    /// OLDEST messages rather than the most recent.
    ///
    /// kd-73. The operator's cancel is looked at between windows: once it is in, no further window
    /// is started and the search comes out as a cancellation of <paramref name="cancellationToken"/>,
    /// which the page files Cancelled (kd-59, kd-57). The window under way runs to its end - no cloud
    /// read takes the token (kd-58) - and a search of one window is not looked at, as before.
    /// </remarks>
    private async Task<MessageTraceResponse> GetChunkedCloudMessageTraceAsync(
        string? sender, string? recipient, DateTime startDate, DateTime endDate, string? subjectFilter, string? messageId,
        CancellationToken cancellationToken)
    {
        var windows = MessageTraceWindowPlanner.Split(startDate, endDate);

        // The overwhelmingly common case - a range inside one window - must behave exactly as it
        // did before, with no extra allocation or merging.
        if (windows.Count == 1)
            return await GetCloudMessageTraceAsync(sender, recipient, startDate, endDate, subjectFilter, messageId, cancellationToken);

        var merged = new MessageTraceResponse();

        for (var i = 0; i < windows.Count; i++)
        {
            if (i > 0)
                cancellationToken.ThrowIfCancellationRequested(); // kd-73: between windows, so none starts after a cancel

            var window = windows[i];
            var partial = await GetCloudMessageTraceAsync(sender, recipient, window.Start, window.End, subjectFilter, messageId, cancellationToken); // kd-58 A10: and each window's wait and command

            if (!string.IsNullOrWhiteSpace(partial.Error))
            {
                // Name the window. "The trace failed" on a 90-day search leaves an operator with no
                // idea which part of their range is missing or whether a retry would help.
                //
                // THROW rather than return an error-bearing response. Returning would let the outer
                // merge treat this as one backend failing while on-prem rows are still rendered as
                // a result - a table with a hole in the middle of the requested range, which is the
                // opposite of the rule this branch exists to enforce. A hole INSIDE a backend's
                // answer is invisible: the rows either side look continuous. RunMessageTraceBackendAsync
                // catches this and marks the whole cloud backend failed, which the page renders as
                // an incomplete result.
                throw new InvalidOperationException(
                    $"window {window.Start:yyyy-MM-dd} to {window.End:yyyy-MM-dd} failed: {partial.Error}");
            }

            merged.Results.AddRange(partial.Results);
            merged.Warnings.AddRange(partial.Warnings);

            if (partial.Truncated)
            {
                // Per-window truncation, reported per window: a 90-day search that saturated one
                // chunk is still complete in the other eight, and a generic banner would imply
                // otherwise.
                merged.Truncated = true;
                merged.Warnings.Add(
                    $"More results exist between {window.Start:yyyy-MM-dd} and {window.End:yyyy-MM-dd} than could be returned. "
                    + "Narrow the date range or add a sender or recipient to see them all.");
            }
        }

        merged.TotalAvailable = merged.Results.Count;
        return merged;
    }

    // kd-59: a cancellation of the search's own token goes out as it is - the operator's cancel is not a backend that failed,
    // and the page files it Cancelled (kd-57). Any other throw, a cancellation the token did not cause included, is this
    // backend's failure, as it always was.
    private async Task<MessageTraceResponse> RunMessageTraceBackendAsync(Func<Task<MessageTraceResponse>> query, string backend, CancellationToken cancellationToken)
    {
        try
        {
            return await query();
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "{Backend} message trace backend failed before returning a response", backend);
            return new MessageTraceResponse { Error = $"{backend} trace failed: {ex.Message}" };
        }
    }

    // kd-58 A10 (E3). The search's cancel ends a window at its wait for a connection or before its command; the window's catch
    // lets that cancel through, and RunMessageTraceBackendAsync lets it out as the operator's cancel (kd-59).
    private async Task<MessageTraceResponse> GetCloudMessageTraceAsync(string? sender, string? recipient, DateTime startDate, DateTime endDate, string? subjectFilter, string? messageId,
        CancellationToken cancellationToken)
    {
        // Read-only: safe to retry on a dead pooled session.
        return await RunPooledReadAsync((ps, tracker) =>
        {
            var response = new MessageTraceResponse();

            try
            {
                var allResults = new List<MessageTraceResult>();
                var normalizedMessageId = NormalizeMessageId(messageId);

                ps.AddCommand("Get-MessageTraceV2")
                  .AddParameter("StartDate", startDate)
                  .AddParameter("EndDate", endDate)
                  .AddParameter("ResultSize", 2000)
                  .AddParameter("ErrorAction", "Stop");

                if (!string.IsNullOrWhiteSpace(sender))
                    ps.AddParameter("SenderAddress", sender);
                if (!string.IsNullOrWhiteSpace(recipient))
                    ps.AddParameter("RecipientAddress", recipient);
                if (!string.IsNullOrWhiteSpace(messageId))
                    ps.AddParameter("MessageId", messageId.Trim());
                if (!string.IsNullOrWhiteSpace(subjectFilter))
                {
                    ps.AddParameter("Subject", subjectFilter);
                    ps.AddParameter("SubjectFilterType", "Contains");
                }

                var results = Invoke(ps, tracker);

                foreach (var msg in results)
                {
                    // A null pipeline element crashes every GetProperty* read below (they
                    // dereference obj.Properties directly). Skip the row, keep the batch.
                    if (msg is null)
                        continue;

                    var subject = msg.Properties["Subject"]?.Value?.ToString() ?? "";
                    var resultMessageId = msg.Properties["MessageId"]?.Value?.ToString() ?? "";
                    if (!MessageIdMatches(resultMessageId, normalizedMessageId))
                        continue;

                    allResults.Add(new MessageTraceResult
                    {
                        Received = GetPropertyDate(msg, "Received"),
                        SenderAddress = GetPropertyString(msg, "SenderAddress"),
                        RecipientAddress = GetPropertyString(msg, "RecipientAddress"),
                        Subject = subject,
                        Status = GetPropertyString(msg, "Status"),
                        MessageId = resultMessageId,
                        Size = GetPropertyLong(msg, "Size"),
                        FromIP = GetPropertyString(msg, "FromIP"),
                        ToIP = GetPropertyString(msg, "ToIP"),
                        MessageTraceId = GetPropertyString(msg, "MessageTraceId", "MessageTraceID"),
                        Backend = "ExchangeOnline"
                    });

                    if (allResults.Count >= MessageTraceResponse.MaxResults)
                    {
                        response.Truncated = true;
                        break;
                    }
                }

                response.Results = allResults;
                response.TotalAvailable = allResults.Count;
            }
            catch (Exception ex) when (IsOutdatedModuleError(ex))
            {
                response.Error = "Get-MessageTraceV2 requires ExchangeOnlineManagement 3.7.0 or later. Please update the module.";
                _logger.LogError(ex, "Get-MessageTraceV2 not available - ExchangeOnlineManagement module may be outdated");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && tracker.ReadCancellation.IsCancellationRequested)) // kd-58 A10: the search's cancel is no failed window
            {
                response.Error = $"Exchange Online trace failed: {ex.Message}";
                _logger.LogError(ex, "Error running Exchange Online message trace");
            }

            return response;
        }, cancellationToken, allowRetry: true);
    }

    private async Task<MessageTraceResponse> GetOnPremMessageTraceAsync(string? sender, string? recipient, DateTime startDate, DateTime endDate, string? subjectFilter, string? messageId, CancellationToken cancellationToken)
    {
        var response = new MessageTraceResponse();
        if (string.IsNullOrWhiteSpace(_onPremServerUri))
        {
            response.Warnings.Add("On-prem message tracking skipped: OnPremExchange:ServerUri is not configured.");
            return response;
        }

        var creds = await GetModuleCredentialsAsync("on-prem message tracking", cancellationToken); // the search's token, so a cancel stops the vault request
        if (creds is null)
        {
            response.Error = $"On-prem message tracking failed: Message Analysis {_moduleCredentials?.SecretIdFieldName ?? "DelineaSecretId"} is not configured or credentials are unavailable.";
            return response;
        }

        return await ThrottledAsync(() => Task.Run(() =>
        {
            var result = new MessageTraceResponse();
            using var runspace = OpenOnPremRunspace(cancellationToken); // a look before the open and once it has opened
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            try
            {
                ConnectOnPrem(ps, creds.Value.username, creds.Value.password, creds.Value.domain, cancellationToken: cancellationToken); // before each attempt and through each pause
                var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                var normalizedMessageId = NormalizeMessageId(messageId);
                var messageIdValues = MessageIdFilterValues(messageId);
                if (messageIdValues.Length == 0)
                    messageIdValues = [string.Empty];

                cancellationToken.ThrowIfCancellationRequested(); // a look before each read
                var servers = GetOnPremTransportServers(ps, session, out var noServersBecause);
                if (servers.Length == 0)
                {
                    // With no list of transport servers the search still runs, against the connected server
                    // alone - and the result says so, since messages other servers handled are not in it.
                    servers = [string.Empty];
                    if (noServersBecause is not null)
                    {
                        _logger.LogWarning(
                            "The on-prem transport servers could not be listed ({Reason}); message tracking searched the connected server only",
                            noServersBecause);
                        result.Warnings.Add("On-prem message tracking searched one server only: the list of transport servers could not be read. Messages handled by other servers may be missing.");
                    }
                }

                var tracking = new List<PSObject>();
                var queryFailures = new List<string>();

                foreach (var server in servers)
                {
                    foreach (var messageIdValue in messageIdValues)
                    {
                        cancellationToken.ThrowIfCancellationRequested(); // a look before each read, outside its catch
                        try
                        {
                            tracking.AddRange(InvokeOnPremMessageTrackingQuery(
                                ps,
                                session,
                                string.IsNullOrWhiteSpace(server) ? null : server,
                                startDate,
                                endDate,
                                sender,
                                recipient,
                                subjectFilter,
                                string.IsNullOrWhiteSpace(messageIdValue) ? null : messageIdValue));
                        }
                        catch (Exception ex)
                        {
                            ps.Commands.Clear();
                            ps.Streams.Error.Clear();
                            var targetServer = string.IsNullOrWhiteSpace(server) ? "default server" : server;
                            queryFailures.Add($"{targetServer}: {ex.Message}");
                        }
                    }
                }

                var mapped = new List<MessageTraceResult>();
                foreach (var item in tracking)
                {
                    // Null pipeline element: skip the row rather than crash the whole trace.
                    if (item is null)
                        continue;

                    var itemMessageId = GetPropertyString(item, "MessageId");
                    if (!MessageIdMatches(itemMessageId, normalizedMessageId))
                        continue;

                    var recipients = GetRecipients(item.Properties["Recipients"]?.Value).DefaultIfEmpty(string.Empty);
                    foreach (var itemRecipient in recipients)
                    {
                        mapped.Add(new MessageTraceResult
                        {
                            Received = GetPropertyDate(item, "Timestamp"),
                            SenderAddress = GetPropertyString(item, "Sender"),
                            RecipientAddress = itemRecipient,
                            Subject = GetPropertyString(item, "MessageSubject"),
                            Status = GetPropertyString(item, "EventId"),
                            MessageId = itemMessageId,
                            Size = GetPropertyLong(item, "TotalBytes"),
                            FromIP = GetPropertyString(item, "ClientIp"),
                            ToIP = GetPropertyString(item, "ServerIp"),
                            MessageTraceId = GetPropertyString(item, "InternalMessageId"),
                            Backend = "OnPrem",
                            EventId = GetPropertyString(item, "EventId"),
                            Server = GetPropertyString(item, "ServerHostname")
                        });
                    }
                }

                result.Results = mapped
                    .GroupBy(r => $"{r.Server}|{r.MessageTraceId}|{r.MessageId}|{r.RecipientAddress}|{r.Received:O}", StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .OrderByDescending(r => r.Received)
                    .Take(MessageTraceResponse.MaxResults)
                    .ToList();
                result.TotalAvailable = result.Results.Count;
                if (tracking.Count >= MessageTraceResponse.MaxResults || result.Results.Count >= MessageTraceResponse.MaxResults)
                    result.Truncated = true;

                if (queryFailures.Count > 0)
                {
                    var sample = string.Join("; ", queryFailures.Take(3));
                    result.Warnings.Add($"Some on-prem message tracking queries failed ({queryFailures.Count}): {sample}");
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) // the search's cancel is no failed search
            {
                result.Error = $"On-prem message tracking failed: {ex.Message}";
                _logger.LogError(ex, "Error running on-prem message tracking log search");
            }
            finally
            {
                RemoveOnPremSession(ps);
            }

            return result;
        }), _onPremThrottle, cancellationToken); // the wait for one of the server's two slots takes the token
    }

    /// <summary>
    /// The names of the on-premises transport servers, each of which holds its own tracking log. Empty
    /// when the lookup fails or names none, with <paramref name="noServersBecause"/> saying which: the
    /// failure's text, or "no servers returned". With no session there is nothing to ask and no reason.
    /// </summary>
    private static string[] GetOnPremTransportServers(PowerShell ps, object? session, out string? noServersBecause)
    {
        noServersBecause = null;
        if (session is null)
            return Array.Empty<string>();

        try
        {
            var script = ScriptBlock.Create("Get-TransportService -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name");
            ps.AddCommand("Invoke-Command")
              .AddParameter("Session", session)
              .AddParameter("ScriptBlock", script);

            var servers = InvokeOptional(ps)
                .Select(r => r.BaseObject?.ToString() ?? r.ToString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (servers.Length == 0)
                noServersBecause = "no servers returned";
            return servers;
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            noServersBecause = ex.Message;
            return Array.Empty<string>();
        }
    }

    private static Collection<PSObject> InvokeOnPremMessageTrackingQuery(
        PowerShell ps,
        object? session,
        string? server,
        DateTime startDate,
        DateTime endDate,
        string? sender,
        string? recipient,
        string? subject,
        string? messageId)
    {
        if (session is null)
            return new Collection<PSObject>();

        var command = new StringBuilder();
        command.Append("Get-MessageTrackingLog");
        command.Append(" -Start ").Append(PowerShellLiteral(startDate));
        command.Append(" -End ").Append(PowerShellLiteral(endDate));
        command.Append(" -ResultSize ").Append(MessageTraceResponse.MaxResults.ToString(CultureInfo.InvariantCulture));
        command.Append(" -ErrorAction SilentlyContinue");
        AddMessageTrackingParameter(command, "Server", server);
        AddMessageTrackingParameter(command, "Sender", sender);
        AddMessageTrackingParameter(command, "Recipients", recipient);
        AddMessageTrackingParameter(command, "MessageSubject", subject);
        AddMessageTrackingParameter(command, "MessageId", messageId);
        command.Append(" | Select-Object Timestamp,Sender,Recipients,MessageSubject,EventId,MessageId,TotalBytes,ClientIp,ServerIp,ServerHostname,InternalMessageId");

        var script = ScriptBlock.Create(command.ToString());
        ps.AddCommand("Invoke-Command")
          .AddParameter("Session", session)
          .AddParameter("ScriptBlock", script);

        return InvokeOptional(ps);
    }

    private static void AddMessageTrackingParameter(StringBuilder command, string parameterName, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        command.Append(" -").Append(parameterName).Append(' ').Append(PowerShellLiteral(value.Trim()));
    }

    private static string PowerShellLiteral(DateTime value) =>
        PowerShellLiteral(value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

    private static string PowerShellLiteral(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string GetPropertyString(PSObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            var value = obj.Properties[name]?.Value;
            if (value != null)
                return value.ToString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static DateTime GetPropertyDate(PSObject obj, string name) =>
        obj.Properties[name]?.Value is DateTime dt ? dt : DateTime.MinValue;

    private static long GetPropertyLong(PSObject obj, string name)
    {
        var value = obj.Properties[name]?.Value;
        if (value is long l) return l;
        if (value is int i) return i;
        return long.TryParse(value?.ToString(), out var parsed) ? parsed : 0;
    }

    private static IEnumerable<string> GetRecipients(object? value)
    {
        if (value == null)
            yield break;
        if (value is string s)
        {
            if (!string.IsNullOrWhiteSpace(s))
                yield return s;
            yield break;
        }
        if (value is System.Collections.IEnumerable items)
        {
            foreach (var item in items)
            {
                var text = item?.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                    yield return text;
            }
        }
    }

    private static bool MessageIdMatches(string value, string? normalizedFilter)
    {
        if (string.IsNullOrWhiteSpace(normalizedFilter))
            return true;
        return string.Equals(NormalizeMessageId(value), normalizedFilter, StringComparison.OrdinalIgnoreCase);
    }

    private static string[] MessageIdFilterValues(string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return Array.Empty<string>();

        var trimmed = messageId.Trim();
        var normalized = NormalizeMessageId(trimmed);
        if (string.IsNullOrWhiteSpace(normalized))
            return Array.Empty<string>();

        return new[] { trimmed, normalized, $"<{normalized}>" }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? NormalizeMessageId(string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return null;
        return messageId.Trim().Trim('<', '>');
    }
}

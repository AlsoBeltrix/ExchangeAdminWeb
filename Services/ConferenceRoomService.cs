using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using CsvHelper;
using CsvHelper.Configuration;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public class ConferenceRoomService : ExchangeServiceBase, Jobs.IConferenceRoomBulkOperations
{
    private readonly ModuleConfigService _moduleConfig;
    private const string ModuleId = "ConferenceRooms";

    public ConferenceRoomService(
        ExoConnectionPool exoPool,
        DelineaService delineaService,
        ModuleConfigService moduleConfig,
        ModuleCredentialService moduleCredentials,
        OperationTraceService operationTrace,
        IConfiguration config,
        ILogger<ConferenceRoomService> logger)
        : base(exoPool, delineaService, logger,
               config["OnPremExchange:ServerUri"] ?? "",
               moduleCredentials,
               ModuleId,
               operationTrace)
    {
        _moduleConfig = moduleConfig;
    }

    // -------------------------------------------------------------------------
    // Config helpers - all group addresses come from module config with fallbacks
    // -------------------------------------------------------------------------

    private string Cfg(string key, string fallback = "")
        => _moduleConfig.GetValue(ModuleId, key) ?? fallback;

    // Environment-specific values come from module config - no hardcoded defaults. When a
    // required group is unconfigured the operation fails closed (see SetRoomTypeAsync
    // preflight); the real values live in deploy-path config/module-config-ConferenceRooms.json.
    private string ArbiterGroup => Cfg("DefaultArbiterGroup");
    private string ExecCoordinatorsGroup => Cfg("ExecConfCoordinatorsGroup");
    private string ExecAdminsGroup => Cfg("ConfExecAdminsGroup");
    private string ExecVPsGroup => Cfg("ConfExecVPsGroup");
    private string ConfAdminsGroup => Cfg("ConfAdminsGroup");
    private string CeoGroup => Cfg("ConfCEOGroup");
    private string ExceptionGroup => Cfg("ConfExceptionGroup");
    private string AdgtAdminsGroup => Cfg("ADGTAdminsGroup");

    // The module's own mail tip texts, each written once: the fixed text of a template before and after its one slot -
    // a contact address a setting supplies - and the texts that have none. A room's mail tip is recognised as a
    // room type's by them (IsRoomTypeMailTip), whatever value its slot holds. The Restricted template
    // outside the ADGT site and the Executive text are only recognised, never given: those two types' mail tips are
    // their settings' text, and an empty setting is none.
    private const string RestrictedTipHead = "This is a restricted room. Email";
    private const string RestrictedTipTail = "for assistance with booking this room.";
    private const string AdgtRestrictedTipTail = "if you need assistance with booking this room.";
    private const string ExecTipDefault = "Only exec admins may book this room.";

    private string RestrictedMailTip => Cfg("RestrictedMailTip");
    private string ExecMailTip => Cfg("ExecMailTip");
    private string AdgtRestrictedMailTip =>
        $"{RestrictedTipHead} {Cfg("ADGTContactEmail")} {AdgtRestrictedTipTail}";

    private string ExecRoomResponse =>
        $"This is an executive only room. Email {Cfg("ExecContactEmail")} if you need assistance.";
    private string RestrictedRoomResponse =>
        $"This is a restricted room. Email {Cfg("RestrictedContactEmail")} for assistance with booking this room.";
    private string AdgtRestrictedRoomResponse =>
        $"For room requests, please send complete details to {Cfg("ADGTContactEmail")} (Note: Reservations are only allowed 14 days before the event date - subject to availability.)";
    private const string VideoRoomMailTip = "This is a video conference room.";
    private const string VideoRoomResponse = "This is a video conference room.";
    private const string CeoRoomResponse = "This is an executive only room.";

    // -------------------------------------------------------------------------
    // Verify (docs/DirectoryObjectVerify-Plan.md A8, B.1, slice V4)
    // -------------------------------------------------------------------------

    /// <summary>
    /// The Verify read of the module's group settings (A8): one <c>Get-Recipient -Identity</c> per address, in this module's
    /// pooled Exchange session. Each answers found - its recipients, with their type; none when Exchange answered that there is
    /// no such object (<see cref="ExchangeServiceBase.ReadUnlessNotFound"/>, the base's not-found translation) - or unreadable,
    /// for any other failure. Reads only: nothing here writes, and no protected-principal check applies to this module (Known
    /// Failure Class 3).
    /// </summary>
    internal Task<IReadOnlyList<VerifyLookupResult>> LookUpRecipientsForVerifyAsync(IReadOnlyList<string> addresses, CancellationToken cancellationToken) =>
        RunPooledReadAsync((ps, tracker) =>
        {
            var answers = new List<VerifyLookupResult>(addresses.Count);
            foreach (var address in addresses)
                answers.Add(ReadRecipientForVerify(ps, tracker, address));
            return (IReadOnlyList<VerifyLookupResult>)answers;
        }, cancellationToken, allowRetry: true);

    // One address: Exchange's not-found is a confirmed absence (no rows); every other failure is unreadable, never missing.
    private static VerifyLookupResult ReadRecipientForVerify(PowerShell ps, ConnectionErrorTracker tracker, string address)
    {
        ps.AddCommand("Get-Recipient")
          .AddParameter("Identity", address)
          .AddParameter("ErrorAction", "Stop");
        System.Collections.ObjectModel.Collection<PSObject> rows;
        try
        {
            rows = ReadUnlessNotFound(ps, tracker);
        }
        catch (Exception ex) when (!IsCancellation(ex))
        {
            return new VerifyLookupResult.Unreadable($"Get-Recipient failed: {ResolveFailure(ex).primary.TrimEnd('.')}");
        }

        return new VerifyLookupResult.Found(rows.Where(r => r is not null).Select(r =>
        {
            var type = r.Properties["RecipientType"]?.Value?.ToString()?.Trim();
            var primary = r.Properties["PrimarySmtpAddress"]?.Value?.ToString()?.Trim();
            var name = r.Properties["DistinguishedName"]?.Value?.ToString()?.Trim();
            return new VerifyDirectoryObject(
                DistinguishedName: string.IsNullOrEmpty(name) ? primary ?? address : name,
                ObjectSid: null, ObjectGuid: null,
                ObjectClass: string.IsNullOrEmpty(type) ? null : type,
                UserPrincipalName: null, Mail: primary, SamAccountName: null);
        }).ToList());
    }

    // -------------------------------------------------------------------------
    // Resolve / Preview
    // -------------------------------------------------------------------------

    /// <summary>A room by the string given - for previews and lookups that no write follows.</summary>
    public async Task<RoomInfo?> GetRoomInfoAsync(string roomEmail)
    {
        // Read-only: safe to retry on a dead pooled session.
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            ps.AddCommand("Get-Mailbox")
              .AddParameter("Identity", roomEmail)
              .AddParameter("ErrorAction", "Stop");
            var mbx = Invoke(ps, tracker).FirstOrDefault();
            return mbx == null ? null : ReadRoomDetails(ps, tracker, mbx, roomEmail);
        }, allowRetry: true);
    }

    /// <summary>
    /// The room the room binder bound, read by its GUID (aud-a2d) - the room every write
    /// of the operation is bound to. Throws unless Exchange returns exactly that mailbox.
    /// </summary>
    /// <param name="cancellationToken">
    /// kd-58 A8 (E3). The caller's cancel: the read's wait for a connection, and the gaps between its commands - Get-Mailbox,
    /// Get-Place, Get-MailboxRegionalConfiguration, each a Get- command through the base's helpers. None, the default - the
    /// page's capture of the old values, the Type path - reads as before.
    /// </param>
    public async Task<RoomInfo?> GetRoomInfoAsync(ValidatedMailbox room, CancellationToken cancellationToken = default)
    {
        // Read-only: safe to retry on a dead pooled session.
        return await RunPooledReadAsync(
            (ps, tracker) => ReadRoomDetails(ps, tracker, ReadValidatedMailbox(ps, tracker, room), room.Identity),
            cancellationToken, allowRetry: true);
    }

    /// <summary>The rest of a room read, for the mailbox <paramref name="mbx"/> already read by <paramref name="identity"/>.</summary>
    private static RoomInfo ReadRoomDetails(PowerShell ps, ConnectionErrorTracker tracker, PSObject mbx, string identity)
    {
        ps.AddCommand("Get-Place")
          .AddParameter("Identity", identity)
          .AddParameter("ErrorAction", "SilentlyContinue");
        var placeResults = InvokeOptional(ps, tracker);
        var place = placeResults.FirstOrDefault();
        if (place is null)
            MailboxGuidIdentityRefusal.NoPlaceFor(identity); // sweep-c item 13: under SilentlyContinue a refused GUID reads as no place

        string timezone = "";
        try
        {
            ps.AddCommand("Get-MailboxRegionalConfiguration")
              .AddParameter("Identity", identity)
              .AddParameter("ErrorAction", "SilentlyContinue");
            var regionalResults = InvokeOptional(ps, tracker);
            var regional = regionalResults.FirstOrDefault();
            timezone = regional?.Properties["TimeZone"]?.Value?.ToString() ?? "";
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && tracker.ReadCancellation.IsCancellationRequested))
        {
            /* best-effort - but not over the caller's cancel (kd-58 A8), which ends the read here */
        }

        return new RoomInfo
        {
            Email = mbx.Properties["PrimarySmtpAddress"]?.Value?.ToString() ?? identity,
            DisplayName = mbx.Properties["DisplayName"]?.Value?.ToString() ?? "",
            RecipientTypeDetails = mbx.Properties["RecipientTypeDetails"]?.Value?.ToString() ?? "",
            CustomAttribute9 = mbx.Properties["CustomAttribute9"]?.Value?.ToString(),
            MailTip = MailTipText(mbx.Properties["MailTip"]?.Value?.ToString()),
            MailTipReported = mbx.Properties["MailTip"] is not null,
            Synced = ReadIsDirSynced(mbx),
            City = place?.Properties["City"]?.Value?.ToString() ?? "",
            Building = place?.Properties["Building"]?.Value?.ToString() ?? "",
            Capacity = int.TryParse(place?.Properties["Capacity"]?.Value?.ToString(), out var cap) ? cap : 0,
            Floor = place?.Properties["Floor"]?.Value?.ToString() ?? "",
            FloorLabel = place?.Properties["FloorLabel"]?.Value?.ToString() ?? "",
            DisplayDeviceName = place?.Properties["DisplayDeviceName"]?.Value?.ToString() ?? "",
            VideoDeviceName = place?.Properties["VideoDeviceName"]?.Value?.ToString() ?? "",
            CountryOrRegion = place?.Properties["CountryOrRegion"]?.Value?.ToString() ?? "",
            State = place?.Properties["State"]?.Value?.ToString() ?? "",
            TimeZone = timezone
        };
    }

    // Room-list naming. The room list IS the building in Microsoft Room Finder; the
    // city above it is derived from each room's Place metadata (set via Set-Place /
    // Set-User), NOT from the list name. Keep these pure + static so the naming rule is
    // unit-testable without a live EXO connection. See
    // docs/ConferenceRooms-BuildingRoomList-Plan.md.
    public static string BuildRoomListName(string building) => $"{building.Trim()} Conference Rooms";
    public static string BuildLegacyRoomListName(string key) => $"RoomList-{key.Trim()}";

    // -------------------------------------------------------------------------
    // Room Finder synced-attribute mapping (City/State/Country -> on-prem AD)
    // -------------------------------------------------------------------------
    // City, StateOrProvince and CountryOrRegion are on-prem-AD-mastered and dir-synced, so
    // EXO Set-User rejects them ("being synchronized from your on-premises organization").
    // They are written on-prem with Set-ADUser instead. EXO Set-User -CountryOrRegion wrote
    // THREE AD attributes as a unit - c (alpha-2), co (English name), countryCode (ISO
    // numeric) - so the replacement must set all three to match existing rooms. See
    // docs/ConferenceRooms-RoomFinderMetadataApply-Plan.md.

    /// <summary>
    /// Maps an ISO 3166-1 alpha-2 country code (as Shaun's CSV provides, e.g. "IE") to the
    /// three AD country attributes EXO's Set-User -CountryOrRegion wrote as a unit:
    /// c (alpha-2, uppercased), co (English short name from RegionInfo, matching existing
    /// room objects), and countryCode (ISO 3166-1 numeric, from the static IsoCountryCodes
    /// table since .NET cannot supply it). Returns null for blank input (nothing to write).
    /// Throws ArgumentException for a non-blank value that is not a recognized alpha-2 code,
    /// so the row fails closed rather than writing a partial/inconsistent country.
    /// </summary>
    public static (string c, string co, int countryCode)? BuildCountryAttributes(string? countryOrRegion)
    {
        if (string.IsNullOrWhiteSpace(countryOrRegion))
            return null;

        var alpha2 = countryOrRegion.Trim().ToUpperInvariant();
        var numeric = IsoCountryCodes.GetNumeric(alpha2);
        // aud-a2v. Neither refusal here names its parameter: an ArgumentException that does adds " (Parameter '<name>')" to
        // its Message, and the Message is the operator's - the row shows it and the preflight logs it - so the refusal ended
        // with a .NET artifact. Nothing reads ParamName.
        if (numeric is null)
            throw new ArgumentException(
                $"'{countryOrRegion}' is not a recognized ISO 3166-1 alpha-2 country code. " +
                $"Use the two-letter code (e.g. IE, US, GB). If this is a new country, add it to IsoCountryCodes.cs.");

        string co;
        try
        {
            co = new System.Globalization.RegionInfo(alpha2).EnglishName;
        }
        catch (ArgumentException)
        {
            // In the IsoCountryCodes table but unknown to this runtime's RegionInfo. Not "extremely unlikely", as this said:
            // Western Sahara (EH) is one on this machine's .NET 10 over the operating system's ICU (measured 2026-10-22,
            // aud-a2v; the only one of the table's 249). Fail closed rather than write c/countryCode without co.
            throw new ArgumentException(
                $"Country '{alpha2}' has no display name on this system; cannot set the 'co' attribute.");
        }

        return (alpha2, co, numeric.Value);
    }

    /// <summary>
    /// Builds the AD attribute set to write via Set-ADUser for a Room Finder row's synced
    /// location fields: l (City), st (StateOrProvince), and the c/co/countryCode country
    /// triple. Blank fields are omitted (not written as empty). Returns an empty dictionary
    /// when nothing is set, so the caller can skip the Set-ADUser call entirely rather than
    /// invoking it with no attributes. Throws ArgumentException for an unmappable country.
    /// </summary>
    public static Dictionary<string, object> BuildSyncedUserAttributes(string? city, string? state, string? countryOrRegion)
    {
        var attrs = new Dictionary<string, object>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(city))
            attrs["l"] = city.Trim();
        if (!string.IsNullOrWhiteSpace(state))
            attrs["st"] = state.Trim();

        var country = BuildCountryAttributes(countryOrRegion);
        if (country is not null)
        {
            attrs["c"] = country.Value.c;
            attrs["co"] = country.Value.co;
            attrs["countryCode"] = country.Value.countryCode;
        }

        return attrs;
    }

    // True when an EXO write was rejected because the object is mastered on-premises
    // (DirSync'd) and must be written on-premises instead. Pure + static so the
    // classification is unit-testable. The two phrases are EXO's stable wording for this
    // condition.
    public static bool IsOnPremMasteredWriteError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;
        return message.Contains("out of the current user's write scope", StringComparison.OrdinalIgnoreCase)
            || message.Contains("being synchronized from your on-premises organization", StringComparison.OrdinalIgnoreCase);
    }

    // Classifies a failed cloud room-list add into one of three actions. Pure + static so the
    // branch is unit-testable without a live AD/EXO connection.
    //  - AdAttributeFix: the room's own AD attributes are wrong (not a room mailbox); on-prem
    //    membership add cannot fix it, so keep the existing guidance and do NOT fall back.
    //  - OnPremFallback: the list is on-prem mastered (DirSync'd) and EXO rejected the cloud
    //    add; retry the membership write on-prem.
    //  - Surface: any other error - report as-is, no fallback, no masking.
    // See docs/ConferenceRooms-OnPremRoomListAdd-Plan.md.
    public enum RoomListAddAction { Surface, AdAttributeFix, OnPremFallback }

    public static RoomListAddAction ClassifyRoomListAddFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return RoomListAddAction.Surface;
        if (message.Contains("NonRoomMailboxAddToRoomList", StringComparison.OrdinalIgnoreCase)
            || message.Contains("isn't a room mailbox", StringComparison.OrdinalIgnoreCase))
            return RoomListAddAction.AdAttributeFix;
        if (IsOnPremMasteredWriteError(message))
            return RoomListAddAction.OnPremFallback;
        return RoomListAddAction.Surface;
    }

    // Success message for a room-list add, distinguishing the direct cloud add from the
    // on-prem-mastered fallback (which only appears after the next directory sync). Pure +
    // static for unit testing.
    public static string BuildRoomListAddedMessage(string roomListName, bool viaOnPrem)
        => viaOnPrem
            ? $"Added to on-prem room list '{roomListName}'. Membership was written on-prem and will appear in Exchange/Room Finder after the organization's next directory synchronization, where there is one."
            : $"Added to room list '{roomListName}'.";

    // aud-a2p. The on-prem add's message when its own write did not put the room on the list: the already-a-member
    // no-op, which wrote nothing, or a membership the read-back confirmed after the add was refused or reported an
    // error, which is not recorded as written (aud-a2n). Neither claims the write the message above describes. Pure +
    // static for unit testing.
    internal static string BuildOnPremRoomListNotWrittenMessage(string roomListName, bool confirmedAfterWrite)
        => confirmedAfterWrite
            ? $"In on-prem room list '{roomListName}', confirmed by reading its group back after this row's add was refused or reported an error: not recorded as written by this row."
            : $"Already in on-prem room list '{roomListName}': no membership change was needed.";

    // aud-a2q. The cloud add's message when its membership read found the room already on the list and nothing was
    // written: the on-prem no-op's message above, for a cloud list. That no-op said "Added to room list". Pure + static
    // for unit testing.
    internal static string BuildRoomListAlreadyInMessage(string roomListName)
        => $"Already in room list '{roomListName}': no membership change was needed.";

    // Step result for "Remove existing permissions": any captured error makes the
    // step fail so the failedSteps aggregation surfaces it. A CEO conversion must
    // never report success while previous permission holders retain access.
    // Pure + static for unit testing. An entry that was gone already - Exchange Online answered that the user held
    // none, and the folder listed again no longer held it - is no error: the step says it apart, done or not.
    public static RoomOperationStep BuildPermissionRemovalStep(IReadOnlyList<string> errors, IReadOnlyList<string>? alreadyGone = null)
    {
        var already = alreadyGone is { Count: > 0 } ? $"{AlreadyInPlaceLead} {string.Join(", ", alreadyGone)}." : null;
        return errors.Count == 0
            ? new RoomOperationStep { Stage = "Remove existing permissions", Success = true, Error = already }
            : new RoomOperationStep
            {
                Stage = "Remove existing permissions",
                Success = false,
                Error = already is null ? string.Join("; ", errors) : $"{string.Join("; ", errors)} {already}"
            };
    }

    // The config keys whose values are required before any Room Type operation may run.
    // The contact-email keys are excluded (used only in cosmetic response text).
    public static readonly string[] RequiredGroupConfigKeys =
    [
        "DefaultArbiterGroup", "ExecConfCoordinatorsGroup", "ConfExecAdminsGroup",
        "ConfExecVPsGroup", "ConfAdminsGroup", "ConfCEOGroup", "ConfExceptionGroup",
        "ADGTAdminsGroup"
    ];

    // Pure, unit-testable: given a (key -> value) view of the required group config, return
    // the keys that are missing/blank. Empty result means the module is configured enough to
    // run a Room Type operation. See docs/ConferenceRooms (fail-closed when unconfigured).
    public static List<string> FindMissingRequiredGroups(Func<string, string?> getValue)
    {
        var missing = new List<string>();
        foreach (var key in RequiredGroupConfigKeys)
        {
            if (string.IsNullOrWhiteSpace(getValue(key)))
                missing.Add(key);
        }
        return missing;
    }

    /// <summary>
    /// Resolve the target room list for a room, keyed on <paramref name="building"/>.
    /// <paramref name="city"/> is used only to detect a stray city-named list that differs
    /// from the building target (so the UI can warn the operator - Option ii). Returns the
    /// canonical-or-legacy target name, whether it already exists, whether the match was the
    /// legacy form, and the name of any differing city-named list found (else null).
    /// </summary>
    public async Task<(string? roomListName, bool exists, bool isLegacy, string? strayCityListName)> ResolveRoomListAsync(string building, string city)
    {
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            var canonicalName = BuildRoomListName(building);

            // Stray city-named list detection (Option ii): only meaningful when the city
            // would produce a different list name than the building target.
            string? strayCityListName = null;
            if (!string.IsNullOrWhiteSpace(city))
            {
                var cityListName = BuildRoomListName(city);
                if (!string.Equals(cityListName, canonicalName, StringComparison.OrdinalIgnoreCase))
                {
                    ps.AddCommand("Get-DistributionGroup")
                      .AddParameter("Identity", cityListName)
                      .AddParameter("ErrorAction", "SilentlyContinue");
                    var cityList = InvokeOptional(ps, tracker);
                    if (cityList.Count > 0)
                        strayCityListName = cityListName;
                }
            }

            var list = FindRoomList(ps, tracker, building);
            return (list.Name, list.Exists, list.IsLegacy, strayCityListName);
        }, allowRetry: true);
    }

    /// <summary>
    /// A building's room list as Exchange reported it (aud-a2f): its name, whether it exists, whether
    /// that is the legacy name, and - for an existing list - whether it is synchronized from
    /// on-premises (<c>IsDirSynced</c>), or null when Exchange did not say; and the primary SMTP
    /// address Exchange holds for it, by which its on-prem group is found (aud-a2k), as Exchange
    /// returned it - null when the list does not exist or Exchange reported none. And its
    /// <c>Guid</c>, "D" form (aud-a2m): every later Exchange call on the list names it by this, never
    /// by the name - null when the list does not exist or Exchange reported no usable one.
    /// </summary>
    /// <remarks>Internal, not private, for the tests (aud-a2p): <see cref="AddToRoomListAsync"/> takes one.</remarks>
    internal sealed record RoomListTarget(string Name, bool Exists, bool IsLegacy, bool? IsDirSynced, string? PrimarySmtpAddress, string? Guid)
    {
        /// <summary>
        /// An existing list synchronized from on-premises. Exchange Online refuses the cloud add to
        /// it, so the room is added on-prem - and only to such a list, once the preflight proved it can.
        /// </summary>
        public bool TakesOnPremFallback => Exists && IsDirSynced == true;
    }

    // The canonical name first, then the legacy form: the order the preview has always used, so the
    // preview and the apply name the same list.
    //
    // aud-a2ac. Each name is read by ReadRoomList, which takes only Exchange's affirmative "no such object" for absence.
    // Both reads used to be made with -ErrorAction SilentlyContinue through InvokeOptional, whose finally clears the error
    // stream, so every failure - an ambiguous identity, a throttled or failed lookup, a permission error - arrived as an
    // empty collection and was read as "this list does not exist". The row then tried the legacy name, and could write to
    // a legacy list because the canonical read had failed rather than answered, or report Exists=false and refuse with the
    // wrong reason. A throw from either read reaches the row before any write, which refuses the row there.
    private static RoomListTarget FindRoomList(PowerShell ps, ConnectionErrorTracker tracker, string building)
    {
        var canonicalName = BuildRoomListName(building);
        var canonical = ReadRoomList(ps, tracker, canonicalName);
        if (canonical.Count > 0)
            return new RoomListTarget(canonicalName, Exists: true, IsLegacy: false, ReadIsDirSynced(canonical[0]), ReadPrimarySmtpAddress(canonical[0]), ReadListGuid(canonical[0]));

        var legacyName = BuildLegacyRoomListName(building);
        var legacy = ReadRoomList(ps, tracker, legacyName);
        if (legacy.Count > 0)
            return new RoomListTarget(legacyName, Exists: true, IsLegacy: true, ReadIsDirSynced(legacy[0]), ReadPrimarySmtpAddress(legacy[0]), ReadListGuid(legacy[0]));

        return new RoomListTarget(canonicalName, Exists: false, IsLegacy: false, IsDirSynced: null, PrimarySmtpAddress: null, Guid: null);
    }

    /// <summary>
    /// aud-a2ac. The one object Exchange Online holds under <paramref name="name"/>, or nothing when it affirmatively says
    /// there is no such object - the only failure that is an answer, decided by the base's <c>IsNotFound</c> from the error
    /// record's structure (aud-a23h) or Exchange's sentence naming this list (kd-89). Every other outcome throws: a lookup
    /// that could not be made says nothing about whether the list exists, and more than one answer is not a list - Exchange
    /// refuses an ambiguous <c>-Identity</c> with an error rather than answering twice, so the count is the defensive half
    /// of the same rule.
    /// </summary>
    private static System.Collections.ObjectModel.Collection<PSObject> ReadRoomList(PowerShell ps, ConnectionErrorTracker tracker, string name)
    {
        ps.AddCommand("Get-DistributionGroup")
          .AddParameter("Identity", name)
          .AddParameter("ErrorAction", "Stop");
        var found = ReadUnlessNotFound(ps, tracker);
        if (found.Count > 1)
            throw new InvalidOperationException($"'{name}' matches {found.Count} recipients in Exchange Online, so it does not name one room list.");
        return found;
    }

    /// <summary>
    /// aud-a2ac. Why a row was refused before anything was written when its room list could not be resolved: the lookup did
    /// not answer, or answered with more than one recipient. It carries Exchange's own words, because what to put right -
    /// a duplicate recipient, a throttle, a permission - is in them.
    /// </summary>
    internal static string RoomListNotResolvedRefusal(string roomListName, string reason) =>
        $"Room list '{roomListName}' could not be resolved in Exchange Online, so it cannot be established which list the room would be added to: {Sentence(reason)}";

    // aud-a2m. The Guid of a list object Exchange returned - this read's, or New-DistributionGroup's for a
    // list the row creates. The name the Building derives is a search: between this read and the add, a
    // second recipient can come to answer to it (Exchange then refuses the add as ambiguous) or the name can
    // move to another object (the add lands there). The Guid can do neither, so it is what the later calls
    // pass, as aud-a2d passes the mailbox GUID. A typed Guid or a string that parses as one, as the property
    // may come back either way; anything else - absent, malformed, all zeros - is no Guid, and the callers
    // refuse rather than fall back to the name.
    private static string? ReadListGuid(PSObject list)
    {
        var value = list.Properties["Guid"]?.Value;
        if (value is PSObject wrapped)
            value = wrapped.BaseObject;
        var guid = value switch
        {
            Guid typed => typed,
            string text when System.Guid.TryParse(text, out var parsed) => parsed,
            _ => System.Guid.Empty,
        };
        return guid == System.Guid.Empty ? null : guid.ToString("D");
    }

    // True, false, or null when the property is absent or not a boolean - which the preflight refuses
    // rather than guesses (aud-a2f).
    private static bool? ReadIsDirSynced(PSObject list) =>
        list.Properties["IsDirSynced"]?.Value switch
        {
            bool value => value,
            PSObject { BaseObject: bool wrapped } => wrapped,
            string text when bool.TryParse(text, out var parsed) => parsed,
            _ => null,
        };

    // aud-a2k. Taken from the object the IsDirSynced read already returned, so the list whose sync
    // state the preflight decides on is the list whose address finds its on-prem group. Not checked
    // here: ResolveAdGroupGuid refuses a blank one at the point of use.
    private static string? ReadPrimarySmtpAddress(PSObject list) =>
        list.Properties["PrimarySmtpAddress"]?.Value?.ToString();

    // The apply's room list, read before any write (aud-a2f). Read-only: safe to retry. kd-58 A8 (E3): the caller's cancel
    // ends it at its wait for a connection or between its two reads (FindRoomList: Get-DistributionGroup through the helpers).
    private Task<RoomListTarget> ResolveRoomListTargetAsync(string building, CancellationToken cancellationToken) =>
        RunPooledReadAsync((ps, tracker) => FindRoomList(ps, tracker, building), cancellationToken, allowRetry: true);

    private static readonly HashSet<string> ValidRoomRecipientTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "RoomMailbox", "RemoteRoomMailbox"
    };

    /// <summary>
    /// The validated room read back by its GUID, and refused unless it is a room mailbox. Returns
    /// the room's details for the operation (its primary address included), or the refusal.
    /// </summary>
    /// <remarks>
    /// aud-a2w. The refusal says nothing of what was written, and is logged nowhere here: each caller - the Finder row and
    /// the Type path - logs it where it refuses and appends " Nothing was written.", the shape ConfirmDirectoryObject has
    /// had since aud-a2r. A line here as well would log every such refusal twice.
    /// </remarks>
    private async Task<(RoomInfo? info, string? error)> ValidateRoomRecipientAsync(ValidatedMailbox room, string roomEmail, CancellationToken cancellationToken = default)
    {
        var info = await GetRoomInfoAsync(room, cancellationToken); // kd-58 A8: the Finder row's read takes the cancel; the Type path's passes none
        if (info == null)
            return (null, $"Room '{roomEmail}' not found.");
        if (!ValidRoomRecipientTypes.Contains(info.RecipientTypeDetails))
            return (null, $"'{roomEmail}' is a {info.RecipientTypeDetails}, not a room mailbox. Conference Room operations require RoomMailbox or RemoteRoomMailbox.");
        return (info, null);
    }

    // -------------------------------------------------------------------------
    // Room Finder - set metadata + add to room list
    // -------------------------------------------------------------------------

    /// <param name="roomEmail">The operator's input, for the result and messages only.</param>
    /// <param name="room">
    /// The room the room binder bound (aud-a2d): every Exchange write takes its GUID and the
    /// Active Directory steps its proven objectGUID. Null refuses before anything is read or written.
    /// </param>
    /// <param name="cancellationToken">
    /// kd-59. The page's activity token, for the two preflights' credential fetches - the
    /// City/State/Country one and the on-prem room-list one - which both run before Set-Place, so a
    /// cancel during either ends the row as a cancellation with nothing written. kd-73: and looked
    /// at once more immediately before Set-Place, so a cancel landing after those fetches ends the
    /// row the same way. kd-75: and a last time inside Set-Place's pooled call, before its command is
    /// built - once because the pool's wait for a free connection took no token. kd-58 A8: before all
    /// of those, the room read and the room-list resolution - their waits for a connection and the gaps
    /// between their commands (E3) - the room-list membership read, each preflight's directory steps
    /// (the runspace, the ActiveDirectory module's import, each read), and Set-Place's own wait for a
    /// connection (E4) take it too, and every catch on the way lets the operator's cancel through; the
    /// row ends as a cancellation with nothing written. The fetches after Set-Place take none on
    /// purpose: a cancel there would leave the room half-configured, the partial these preflights
    /// exist to prevent, so once the first write is made the row runs on.
    /// </param>
    public async Task<RoomOperationResult> SetRoomMetadataAndListAsync(
        string roomEmail, ValidatedMailbox? room, string city, string building, int capacity,
        string floor, string floorLabel, string displayDevice, string videoDevice,
        string countryOrRegion, string state, string timezone, CancellationToken cancellationToken = default,
        WriteAuthority? authority = null)
    {
        var result = new RoomOperationResult { Email = roomEmail };

        // The operator's permission, asked again immediately before each write the row sends - after the room's read, the
        // preflights and every wait for a connection or the directory: a refusal sends that write and none after it. None
        // for a queued job's row, which the job runner authorises.
        var recheck = RecheckOf(authority);

        // Sweep item 28. The row's Active Directory work - its four AD paths - shares one credential lookup and one directory
        // runspace, disposed when the row ends, where each path used to look the credential up and open, import and prepare a
        // runspace of its own.
        using var directory = new ConferenceRoomDirectorySession();

        // aud-a2v. The row's own three refusals, before its preflights, are logged as its paths' are (aud-a2t, aud-a2u): once,
        // at Warning, where the row refuses, naming the room as typed and the refusal. They reached only the result and the
        // audit. Nothing is written before any of them - the room's read is the only call - so the line says so. Here, not in
        // ValidateRoomRecipientAsync, which SetRoomTypeAsync shares.
        // aud-a2w. And each message says so at its end, as both preflights' do since aud-a2v - one rule for the module: the
        // time-zone and recipient refusals are built without " Nothing was written.", logged so, and returned with it. Not the
        // validated-mailbox refusal, which already says "so nothing was written" in its own words and is shared with other
        // modules.
        if (room is null)
        {
            result.Success = false;
            result.Message = ValidatedMailbox.Refusal(roomEmail);
            _logger.LogWarning("Room Finder apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, result.Message);
            return result;
        }

        if (!string.IsNullOrWhiteSpace(timezone))
        {
            try { TimeZoneInfo.FindSystemTimeZoneById(timezone); }
            catch (TimeZoneNotFoundException)
            {
                var refusal = $"Invalid timezone: '{timezone}'.";
                result.Success = false;
                result.Message = $"{refusal} Nothing was written.";
                _logger.LogWarning("Room Finder apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
                return result;
            }
        }

        // Not a room mailbox, or - defensively, as GetRoomInfoAsync(ValidatedMailbox) returns a room or throws - not found:
        // one line for either.
        // aud-a2w. The read throws when Exchange returns another mailbox or none (ReadValidatedMailbox) or a cmdlet fails, and
        // nothing logged that: the pool rethrows it, and the page's catch, like the bulk row's, audits and notifies but writes
        // no log line. So the throw is logged here - once, at Warning, as the row's refusals are, the row failing closed
        // before any write - and rethrown as it was, so the outcome and the callers' audit and notification are unchanged.
        (RoomInfo? info, string? error) recipient;
        try
        {
            recipient = await ValidateRoomRecipientAsync(room, roomEmail, cancellationToken); // kd-58 A8: the read takes the cancel
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) // kd-58 A8: the operator's cancel is no failed read
        {
            _logger.LogWarning(ex, "Room Finder apply for {Room}: reading the room failed; nothing was written: {Error}", roomEmail, ex.Message);
            throw;
        }
        var (roomInfo, recipientError) = recipient;
        if (recipientError != null || roomInfo == null)
        {
            var refusal = recipientError ?? $"Room '{roomEmail}' not found.";
            result.Success = false;
            result.Message = $"{refusal} Nothing was written.";
            _logger.LogWarning("Room Finder apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
            return result;
        }

        // Preflight the AD step BEFORE any mutation. Set-Place (Step 1) commits EXO-side
        // metadata; if the AD prerequisites for Step 2 are bad (unmappable country, missing/
        // unavailable credential, no validated AD object) we must fail the row here so EXO is
        // never partially written. Without this guard a bad-AD row was reported failed but had
        // already committed Set-Place - the partial-apply defect from the 2026-06-17 review.
        // aud-a2q. It also proves the server the write is to use - the object read through it - and
        // hands it over, so the write goes nowhere the preflight did not reach the object.
        var (adPreflightError, adServer) = await PreflightSyncedAttributesViaAdAsync(room, roomEmail, city, state, countryOrRegion, directory, cancellationToken);
        if (adPreflightError != null)
        {
            result.Success = false;
            result.Message = adPreflightError;
            result.Steps.Add(new RoomOperationStep { Stage = "Set-ADUser preflight (City/State/Country)", Success = false, Error = adPreflightError });
            return result;
        }

        // aud-a2f. The room list, the same way and for the same reason: resolved here, and when it
        // is synchronized from on-premises its on-prem add proven here, before Set-Place. Checked
        // only at the add, a proven AD object, the AD credential, that object and the list's on-prem
        // group were all first tested after Set-Place and the timezone had committed - so a
        // cloud-only room on a synced list came back partial on every re-run.
        RoomListTarget? roomList = null;
        if (!string.IsNullOrWhiteSpace(building))
        {
            // aud-a2ac. A lookup that did not answer, or answered with more than one recipient, refuses the row here - before
            // Set-Place and every other write. It used to be swallowed by the read's own -ErrorAction SilentlyContinue and
            // read as "this list does not exist", which sent the row to the legacy name or on as if the building had none.
            try
            {
                roomList = await ResolveRoomListTargetAsync(building, cancellationToken); // kd-58 A8: the resolution takes the cancel
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) // kd-58 A8: the operator's cancel is no refusal
            {
                var refusal = RoomListNotResolvedRefusal(BuildRoomListName(building), ex.Message);
                _logger.LogWarning(ex, "Room-list resolution for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, BuildRoomListName(building), refusal);
                result.Success = false;
                result.Message = $"{refusal} Nothing was written.";
                result.Steps.Add(new RoomOperationStep { Stage = "Room list resolution", Success = false, Error = result.Message });
                return result;
            }

            var listPreflightError = await PreflightRoomListAsync(room, roomInfo.Email, roomEmail, roomList, directory, cancellationToken);
            if (listPreflightError != null)
            {
                result.Success = false;
                result.Message = listPreflightError;
                result.Steps.Add(new RoomOperationStep { Stage = "Room list preflight", Success = false, Error = listPreflightError });
                return result;
            }
        }

        // kd-73. The operator's cancel, looked at once more before the first write. It can land after the last
        // preflight's last directory read (kd-58 A8 gave those steps and the room list's resolution looks of their own)
        // and nothing has been written yet, so the row still ends as a cancellation with nothing written. Past
        // Set-Place's wait for a connection nothing takes the token (kd-59): once Set-Place is sent, the row runs on.
        cancellationToken.ThrowIfCancellationRequested();

        // Step 1: Set-Place (EXO) - Building/Capacity/Floor/devices are NOT dir-synced, so
        // EXO accepts them. City is intentionally NOT sent here; it is a synced attribute
        // written on-prem in Step 2.
        // Single-write (Set-Place): safe to retry on a dead pooled session. This is the step
        // that failed mid-batch in the observed bug (CR-BUG-1) before any cmdlet committed.
        var cancelledBeforeSetPlace = false;
        // Whether the claim made immediately before Set-Place refused it: nothing was sent.
        var placeWithheld = false;
        // Why Set-Place's outcome is not known, when it was sent, not answered, and its read-back did not show it.
        string? placeNotConfirmed = null;
        var placeResult = await RunAsync((ps, tracker) =>
        {
            // kd-75. The check above runs before RunAsync, whose borrow then waited for a free pool connection with no token,
            // so a cancel during that wait was not seen and Set-Place ran once a connection freed. kd-58 A8: the borrow takes
            // the token now (E4), and a cancel during the wait ends the row there. The token is still looked at here, once
            // the connection is held and before the command is built - for the moment between the borrow's last look and
            // this call, and on a retry, which runs only when the first attempt provably sent nothing. Nothing has been
            // sent, so the row still ends as a cancellation with nothing written. Marked rather than thrown: RunAsync takes
            // a throw for a failed Set-Place.
            if (cancellationToken.IsCancellationRequested)
            {
                cancelledBeforeSetPlace = true;
                return;
            }

            _operationTrace?.Step("SetPlace", backend: "EXO", command: "Set-Place", target: room.Identity);
            var placeCmd = ps.AddCommand("Set-Place")
              .AddParameter("Identity", room.Identity)
              .AddParameter("Building", building)
              .AddParameter("Capacity", capacity)
              .AddParameter("Floor", floor)
              .AddParameter("ErrorAction", "Stop");
            if (!string.IsNullOrWhiteSpace(floorLabel))
                placeCmd.AddParameter("FloorLabel", floorLabel);
            if (!string.IsNullOrWhiteSpace(displayDevice))
                placeCmd.AddParameter("DisplayDeviceName", displayDevice);
            if (!string.IsNullOrWhiteSpace(videoDevice))
                placeCmd.AddParameter("VideoDeviceName", videoDevice);
            // The claim that the write is being issued, the last thing before it is handed over - after the trace and
            // the command's construction - on this attempt and on any retry the pool makes: a circuit revoked meanwhile
            // refuses, and nothing is sent.
            if (recheck?.AtTheCommand() is not null)
            {
                ps.Commands.Clear();
                placeWithheld = true;
                return;
            }
            try
            {
                Invoke(ps, tracker);
                result.ConfirmedWrite = true;
                result.Steps.Add(new RoomOperationStep { Stage = "Set-Place", Success = true });
            }
            catch (Exception ex)
            {
                // Sent and not answered, by the rule Room Type's writes are read by: the room's place, read back once on
                // this connection, decides. Showing the values sent, Set-Place is done; otherwise its outcome is not
                // known, and the row stops. A refusal, or the pre-flight error, leaves as it did.
                if (NotAnswered(ex, tracker) is not { } lost)
                    throw;
                var readBack = PlaceReadBack(ps, tracker, room.Identity, building, capacity, floor, floorLabel, displayDevice, videoDevice);
                if (readBack is null)
                {
                    result.InPlaceAfterLostReply.Add("Building/Capacity/Floor (Set-Place)");
                    result.Steps.Add(new RoomOperationStep { Stage = "Set-Place", Success = true, Error = $"Set-Place was sent, and {lost.NotKnownBecause} Read back, the room's place shows the values sent." });
                }
                else
                {
                    placeNotConfirmed = $"{lost.NotKnownBecause} {readBack}";
                    result.Steps.Add(NotConfirmedStep("Set-Place", $"Set-Place was sent, and {placeNotConfirmed}"));
                }
            }
        }, allowRetry: true, cancellationToken: cancellationToken, beforeFirstCommand: recheck); // kd-58 A8 (E4): the wait for a connection takes the token, the call does not

        // kd-75. Thrown here, once the pool has the connection back, as the check before RunAsync throws: the page files it
        // Cancelled (kd-57), not as a Set-Place that failed.
        if (cancelledBeforeSetPlace)
            throw new OperationCanceledException(cancellationToken);

        // The operator's permission refused Set-Place at its ask: nothing was sent, and the row is the refusal it is.
        if ((!placeResult.Success || placeWithheld) && recheck?.Refusal is { } refusedFirst)
        {
            result.Success = false;
            result.RecheckRefusal = refusedFirst;
            result.Message = refusedFirst.Message;
            return result;
        }

        if (!placeResult.Success)
        {
            result.Success = false;
            result.Message = placeResult.Message;
            result.Steps.Add(new RoomOperationStep { Stage = "Set-Place", Success = false, Error = placeResult.Message });
            return result;
        }

        // Set-Place was sent and its outcome is not known: nothing is known written, nothing after it is sent, and the row
        // is filed Undetermined - never failed, never a success.
        if (placeNotConfirmed is not null)
        {
            var anyLocation = !string.IsNullOrWhiteSpace(city) || !string.IsNullOrWhiteSpace(state) || !string.IsNullOrWhiteSpace(countryOrRegion);
            result.Success = false;
            result.Undetermined = true;
            result.Message = $"Not confirmed: whether Building/Capacity/Floor were set in Exchange Online is not known: {placeNotConfirmed}"
                + $"{NotAttemptedAfter(timeZoneAndHours: !string.IsNullOrWhiteSpace(timezone), roomList, first: anyLocation ? "City/State/Country" : null)} {CheckBeforeReRunning}";
            return result;
        }

        // Step 2: Set-ADUser (on-prem AD) - City/State/Country are dir-synced AD attributes
        // that EXO Set-User rejects. Written on the on-prem object instead (the bug fix).
        _operationTrace?.Step("SetADUser", backend: "AD", command: "Set-ADUser", target: room.DirectoryObjectGuid ?? roomEmail);
        var (adError, adWritten, adConfirmed, adUnknown, adWithheld) = await SetSyncedAttributesViaAdAsync(room, roomEmail, city, state, countryOrRegion, adServer, directory, recheck);
        if (adWithheld is not null)
        {
            // Set-Place is written; the operator's permission refused City/State/Country at its ask, so neither they nor
            // anything after them was sent.
            result.Success = false;
            result.Partial = true;
            result.RecheckRefusal = adWithheld;
            result.Message = $"Partial: Building/Capacity/Floor were set in Exchange Online. City/State/Country were not written: {adError}{NotAttemptedAfter(timeZoneAndHours: !string.IsNullOrWhiteSpace(timezone), roomList)}";
            result.Steps.Add(new RoomOperationStep { Stage = "Set-ADUser (City/State/Country)", Success = false, Error = adError });
            return result;
        }
        // aud-a2g. The object Set-ADUser wrote, if it wrote one - recorded now, so a later step
        // failing cannot hide it, and only from the write itself, so a row that wrote nothing in
        // Active Directory cannot claim it did.
        result.WrittenDirectoryObject = adWritten;
        if (adWritten is not null)
            result.ConfirmedWrite = true;
        // aud-a2q. And why, if Set-ADUser reported an error and the values read back in place, no
        // object is named for them: the audit records this in that place, and the step below shows it.
        result.DirectoryAttributesConfirmed = adConfirmed;
        if (adError != null)
        {
            // Set-Place already committed EXO metadata; this row is now half-configured. A write that was sent and whose
            // read-back could not be made is not a write known to have failed: whether the values are there is not
            // known, and the row is filed Undetermined, as the room type's is.
            result.Success = false;
            result.Partial = true;
            result.Undetermined = adUnknown;
            // The row stops here: the steps after this one were not attempted, and the result names them.
            var skipped = NotAttemptedAfter(timeZoneAndHours: !string.IsNullOrWhiteSpace(timezone), roomList);
            result.Message = adUnknown
                ? $"Partial: Building/Capacity/Floor were set in Exchange Online. Whether City/State/Country were written on-premises is not known: {Sentence(adError)}{skipped} Check the room's City, State and Country ({string.Join(", ", SyncedAttributesReadBack)}) on-premises before re-running."
                : $"Partial: Building/Capacity/Floor were set in Exchange Online, but City/State/Country failed: {Sentence(adError)}{skipped} Re-run this row after fixing the cause.";
            result.Steps.Add(new RoomOperationStep { Stage = "Set-ADUser (City/State/Country)", Success = false, Error = adError });
            return result;
        }
        result.Steps.Add(new RoomOperationStep { Stage = "Set-ADUser (City/State/Country)", Success = true, Error = adConfirmed });

        // Step 3: Timezone + WorkDays (EXO) - mailbox regional config is not synced.
        if (!string.IsNullOrWhiteSpace(timezone))
        {
            // What a partial result says is in place before the time zone: the metadata; City/State/Country only when
            // they were asked for - none asked for, no Set-ADUser was sent and none is claimed - and, when the read-back
            // found them in place after Set-ADUser reported an error, as that; and the time zone when it is set.
            var locationAsked = !string.IsNullOrWhiteSpace(city) || !string.IsNullOrWhiteSpace(state) || !string.IsNullOrWhiteSpace(countryOrRegion);
            string SetBefore(bool zone)
            {
                var done = new List<string> { "metadata" };
                if (locationAsked)
                    done.Add(adConfirmed is null ? "City/State/Country" : "City/State/Country (read back in place after Set-ADUser reported an error)");
                if (zone)
                    done.Add("the time zone");
                return done.Count == 1 ? "metadata was set" : $"{string.Join(", ", done.Take(done.Count - 1))} and {done[^1]} were set";
            }

            // Whether the operator's permission refused the working hours at their ask, once the time zone was written.
            var hoursWithheld = false;
            // Whether the claim made immediately before the time zone refused it: nothing of this step was sent.
            var zoneWithheld = false;
            // Why the time zone's outcome, or the working hours', is not known, when one was sent, not answered and - the
            // time zone - its read-back did not show it. Nothing is sent after it.
            string? zoneNotConfirmed = null;
            string? hoursNotConfirmed = null;
            // What the step says of a time zone sent, not answered, and shown by its read-back.
            string? zoneReadBackShown = null;
            // Whether the time zone is set - taken, or shown by its read-back - when the working hours after it fail.
            var zoneSet = false;
            var tzResult = await RunAsync((ps, tracker) =>
            {
                _operationTrace?.Step("SetTimezone", backend: "EXO", command: "Set-MailboxRegionalConfiguration", target: room.Identity);
                ps.AddCommand("Set-MailboxRegionalConfiguration")
                  .AddParameter("Identity", room.Identity)
                  .AddParameter("TimeZone", timezone)
                  .AddParameter("ErrorAction", "Stop");
                // The claim, the last thing before the time zone is handed over, after the trace and the command's
                // construction: a circuit revoked meanwhile refuses, and neither it nor the working hours are sent.
                if (recheck?.AtTheCommand() is not null)
                {
                    ps.Commands.Clear();
                    zoneWithheld = true;
                    return;
                }
                // Each write is read on a tracker of its own, so one write's failure is never read as another's; what it
                // flagged of the connection is carried to the run's, which the pool reads.
                var zoneTracker = new ConnectionErrorTracker();
                try
                {
                    Invoke(ps, zoneTracker);
                }
                catch (Exception ex)
                {
                    // Sent and not answered: the room's time zone, read back once on this connection, decides. A refusal
                    // leaves as it did.
                    if (NotAnswered(ex, zoneTracker) is not { } lost)
                        throw;
                    if (TimeZoneReadBack(ps, tracker, room.Identity, timezone) is { } notShown)
                    {
                        zoneNotConfirmed = $"{lost.NotKnownBecause} {notShown}";
                        result.Steps.Add(NotConfirmedStep("Set-Timezone/WorkDays", $"Set-MailboxRegionalConfiguration was sent, and {zoneNotConfirmed}"));
                        return;
                    }
                    zoneReadBackShown = $"Set-MailboxRegionalConfiguration was sent, and {lost.NotKnownBecause} Read back, the room's time zone is the one sent.";
                }
                finally
                {
                    CalendarPermissionService.Carry(zoneTracker, tracker);
                }
                zoneSet = true;
                if (zoneReadBackShown is null)
                    result.ConfirmedWrite = true;
                else
                    result.InPlaceAfterLostReply.Add("the time zone");

                ps.AddCommand("Set-MailboxCalendarConfiguration")
                  .AddParameter("Identity", room.Identity)
                  .AddParameter("WorkingHoursTimeZone", timezone)
                  .AddParameter("WorkDays", "None")
                  .AddParameter("ErrorAction", "Stop");
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    ps.Commands.Clear();
                    hoursWithheld = true;
                    return;
                }
                var hoursTracker = new ConnectionErrorTracker();
                try
                {
                    Invoke(ps, hoursTracker);
                }
                catch (Exception ex)
                {
                    // Sent and not answered: nothing in the flow reads the working hours, so their outcome is not known.
                    if (NotAnswered(ex, hoursTracker) is not { } lost)
                        throw;
                    hoursNotConfirmed = lost.NotKnownBecause;
                    result.Steps.Add(NotConfirmedStep("Set-Timezone/WorkDays", $"Set-MailboxCalendarConfiguration was sent, and {hoursNotConfirmed}"));
                    return;
                }
                finally
                {
                    CalendarPermissionService.Carry(hoursTracker, tracker);
                }
                result.ConfirmedWrite = true;
                result.Steps.Add(new RoomOperationStep { Stage = "Set-Timezone/WorkDays", Success = true, Error = zoneReadBackShown });
            }, beforeFirstCommand: recheck);

            // The operator's permission refused the time zone, or the working hours after it, at its ask: what was
            // written stands and is said, and nothing after the refusal was sent.
            if (recheck?.Refusal is { } refusedAtTheZone && (hoursWithheld || zoneWithheld || !tzResult.Success))
            {
                var notSent = WithheldBecause(refusedAtTheZone);
                result.Success = false;
                result.Partial = true;
                result.RecheckRefusal = refusedAtTheZone;
                result.Message = hoursWithheld
                    ? $"Partial: {SetBefore(zone: true)}, but the working hours were not written: {notSent}{NotAttemptedAfter(timeZoneAndHours: false, roomList)}"
                    : $"Partial: {SetBefore(zone: false)}, but the time zone and working hours were not written: {notSent}{NotAttemptedAfter(timeZoneAndHours: false, roomList)}";
                result.Steps.Add(new RoomOperationStep { Stage = "Set-Timezone/WorkDays", Success = false, Error = notSent });
                return result;
            }

            // The time zone, or the working hours after it, was sent and its outcome is not known: what was written stands
            // and is said, nothing after it was sent, and the row is filed Undetermined.
            if (zoneNotConfirmed is not null || hoursNotConfirmed is not null)
            {
                result.Success = false;
                result.Partial = true;
                result.Undetermined = true;
                result.Message = zoneNotConfirmed is not null
                    ? $"Partial: {SetBefore(zone: false)}, but whether the time zone was set is not known: {zoneNotConfirmed}{NotAttemptedAfter(timeZoneAndHours: false, roomList, first: "the working hours")} {CheckBeforeReRunning}"
                    : $"Partial: {SetBefore(zone: true)}, but whether the working hours were set is not known: {hoursNotConfirmed}{NotAttemptedAfter(timeZoneAndHours: false, roomList)} {CheckBeforeReRunning}";
                return result;
            }

            if (!tzResult.Success)
            {
                // Earlier steps (Set-Place, and City/State/Country) already committed.
                result.Success = false;
                result.Partial = true;
                result.Message = zoneSet
                    ? $"Partial: {SetBefore(zone: true)}, but the working hours failed: {Sentence(tzResult.Message)}{NotAttemptedAfter(timeZoneAndHours: false, roomList)} Re-run this row after fixing the cause."
                    : $"Partial: {SetBefore(zone: false)}, but timezone/working-hours failed: {Sentence(tzResult.Message)}{NotAttemptedAfter(timeZoneAndHours: false, roomList)} Re-run this row after fixing the cause.";
                if (zoneReadBackShown is not null)
                    result.Steps.Add(new RoomOperationStep { Stage = "Set-Timezone", Success = true, Error = zoneReadBackShown });
                result.Steps.Add(new RoomOperationStep { Stage = "Set-Timezone/WorkDays", Success = false, Error = tzResult.Message });
                return result;
            }
        }

        // Step 4: Room list - keyed on building (the room list IS the building; city is
        // metadata only). A room with no building is not added to any list. The list is the one
        // resolved and proven before the writes (aud-a2f), not looked up again.
        (string Sentence, List<string> Kinds)? listInPlace = null;
        // The membership the list's read showed after an add that got no answer or an error, as its step says it.
        string? listAfterLostReply = null;
        if (roomList is not null)
        {
            var listResult = await AddToRoomListAsync(room, roomInfo.Email, roomEmail, roomList, directory, recheck);
            if (listResult.AlreadyInPlace is { } listSaid)
                listInPlace = (listSaid, listResult.AlreadyInPlaceKinds);
            if (listResult.ConfirmedWrite)
                result.ConfirmedWrite = true;
            result.InPlaceAfterLostReply.AddRange(listResult.InPlaceAfterLostReply);
            if (listResult is { Success: true, InPlaceAfterLostReply.Count: > 0 })
                listAfterLostReply = listResult.Message;
            result.WrittenDirectoryObject ??= listResult.WrittenDirectoryObject; // the on-prem add's (aud-a2g)
            // aud-a2n. Why, if the list add confirmed a membership it is not known to have written, no
            // object is named for it: the audit records this in its place.
            result.DirectoryMembershipConfirmed = listResult.DirectoryMembershipConfirmed;
            result.Steps.AddRange(listResult.Steps);
            // A list this row created is said in every outcome after it - its name and the identity Exchange returned -
            // since a job's row keeps the message and not the steps.
            var createdList = listResult.Steps.Any(s => s.Success && s.Stage.StartsWith("Create room list", StringComparison.Ordinal));
            var listCreated = $"room list '{roomList.Name}' was created"
                + (listResult.CreatedRoomListIdentity is { } createdIdentity ? $" (identity {createdIdentity})" : "");
            if (listResult.RecheckRefusal is { } listWithheld)
            {
                // The operator's permission refused the room list's create or add at its ask: what was written before it
                // stands and is said, and nothing after the refusal was sent.
                result.Success = false;
                result.Partial = true;
                result.RecheckRefusal = listWithheld;
                result.Message = createdList
                    ? $"Partial: room metadata was set and {listCreated}, but the room was not added to it: {listResult.Message}"
                    : $"Partial: room metadata was set, but the room was not added to room list '{roomList.Name}': {listResult.Message}";
                return result;
            }
            if (listResult.Undetermined)
            {
                // The list's create or the room's add was sent and its outcome is not known: what was written before it
                // stands, and the row is filed Undetermined.
                result.Success = false;
                result.Partial = true;
                result.Undetermined = true;
                result.Message = $"Partial: room metadata was set{(createdList ? $" and {listCreated}" : "")}, but {listResult.Message} {listResult.NotKnownCheck ?? CheckBeforeReRunning}";
                return result;
            }
            if (!listResult.Success)
            {
                if (listResult.AdAttributeFixRequired)
                {
                    result.AdAttributeFixRequired = true;
                    result.AdAttributeDetail = listResult.AdAttributeDetail;
                }
                // Metadata (and City/State/Country) already committed; only the room-list
                // membership failed, so the room is half-configured.
                result.Success = false;
                result.Partial = true;
                // The add was not made and nothing was sent for it (RoomOperationResult.RoomListAddNotMade says when).
                if (listResult.RoomListAddNotMade)
                {
                    result.Message = $"Partial: room metadata was set, but the room was not added to room list '{roomList.Name}': {Sentence(listResult.Message)}";
                    return result;
                }
                result.Message = createdList
                    ? $"Partial: room metadata was set and {listCreated}, but adding the room to it failed: {listResult.Message} Re-run this row after fixing the cause."
                    : $"Partial: room metadata was set, but adding the room to its room list failed: {listResult.Message} Re-run this row after fixing the cause.";
                return result;
            }
        }

        result.Success = true;
        // aud-a2q. Values the read-back found in place after Set-ADUser reported an error are not
        // claimed as written by this row. The admin notification does not carry a success's message:
        // since aud-a2r it carries the detail, on a row of its own (NotificationDetails).
        result.Message = string.IsNullOrWhiteSpace(city) && string.IsNullOrWhiteSpace(state) && string.IsNullOrWhiteSpace(countryOrRegion)
            ? "Room metadata and room list configured."
            : adConfirmed is null
                ? $"Room metadata and room list configured. City/State/Country were written on-prem, read back from {DirectoryServerSaid(adServer)}, and will appear in Exchange/Room Finder after the organization's next directory synchronization, where there is one."
                : $"Room metadata and room list configured. City/State/Country read back from {DirectoryServerSaid(adServer)} as set on-prem after Set-ADUser reported an error, and will appear in Exchange/Room Finder after the organization's next directory synchronization, where there is one.";
        // A room-list membership this row found in place rather than made is said with the success, so the job's row,
        // which keeps the message, carries it too.
        if (listInPlace is { } inPlace)
        {
            result.AlreadyInPlace = inPlace.Sentence;
            result.AlreadyInPlaceKinds.AddRange(inPlace.Kinds);
            result.Message += $" {inPlace.Sentence}";
        }
        if (listAfterLostReply is not null)
            result.Message += $" {listAfterLostReply}";
        return result;
    }

    // What a Room Finder row that stopped at a step did not go on to attempt, as a sentence its message carries: the time
    // zone and working hours when the row has a time zone, and the room list when it has one. Empty when the step it
    // stopped at was its last.
    private static string NotAttemptedAfter(bool timeZoneAndHours, RoomListTarget? roomList, string? first = null)
    {
        var skipped = new List<string>();
        if (first is not null)
            skipped.Add(first);
        if (timeZoneAndHours)
            skipped.Add("the time zone and working hours");
        if (roomList is not null)
            skipped.Add($"adding the room to room list '{roomList.Name}'");
        return skipped.Count == 0 ? "" : $" Not attempted after it: {string.Join(", ", skipped)}.";
    }

    // What a Room Finder row whose write's outcome is not known ends with.
    private const string CheckBeforeReRunning = "Check the room in Exchange Online before re-running.";

    /// <summary>
    /// A Room Finder step that was sent and whose outcome is not known: its own outcome in the row's step list - neither
    /// done nor failed - with why, after "Not confirmed: ".
    /// </summary>
    private static RoomOperationStep NotConfirmedStep(string stage, string why) =>
        new() { Stage = stage, Success = false, NotConfirmed = true, Error = $"Not confirmed: {why}" };

    // Whether a failed write's own record files it as a refusal of something that already exists - by its category,
    // never its words.
    private static bool RefusedAsAlreadyThere(Exception failure)
    {
        for (var (cause, depth) = (failure, 0); cause is not null && depth < 16; cause = cause.InnerException, depth++)
        {
            if ((cause as IContainsErrorRecord)?.ErrorRecord is { CategoryInfo.Category: ErrorCategory.ResourceExists })
                return true;
        }
        return false;
    }

    /// <summary>
    /// The room's place read back once, on the connection Set-Place was sent on, after Set-Place was sent and not
    /// answered: null when it shows every value Set-Place sent; otherwise what the read showed, as a sentence. A read that
    /// fails shows nothing (<see cref="ReadBackOnce"/>).
    /// </summary>
    private static string? PlaceReadBack(PowerShell ps, ConnectionErrorTracker run, string identity, string building, int capacity, string floor,
        string floorLabel, string displayDevice, string videoDevice)
    {
        var place = ReadBackOnce(ps, run, "Get-Place", identity);
        if (place is null)
            return "The room's place could not be read back.";

        // Each property sent must be on the answer, and compare as its type: Set-Place takes Building and the labels as
        // text and Capacity and Floor as whole numbers. A property the answer omits, or one that cannot be compared,
        // shows nothing; a text sent empty - a clear - is shown by an empty or a null value.
        object? Reported(string name, out bool present)
        {
            var property = place.Properties[name];
            present = property is not null;
            return property?.Value is PSObject wrapped ? wrapped.BaseObject : property?.Value;
        }
        bool ShowsText(string name, string sent)
        {
            var value = Reported(name, out var present);
            return present && (string.IsNullOrEmpty(sent) ? string.IsNullOrEmpty(value?.ToString()) : value?.ToString() == sent);
        }
        static bool WholeNumber(object? value, out long number)
        {
            number = 0;
            return value is not null
                && long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        }
        bool ShowsNumber(string name, string sent) =>
            WholeNumber(sent, out var asked) && WholeNumber(Reported(name, out var present), out var shown) && present && shown == asked;
        var matches = ShowsText("Building", building)
            && ShowsNumber("Capacity", capacity.ToString(CultureInfo.InvariantCulture))
            && ShowsNumber("Floor", floor)
            && (string.IsNullOrWhiteSpace(floorLabel) || ShowsText("FloorLabel", floorLabel))
            && (string.IsNullOrWhiteSpace(displayDevice) || ShowsText("DisplayDeviceName", displayDevice))
            && (string.IsNullOrWhiteSpace(videoDevice) || ShowsText("VideoDeviceName", videoDevice));
        return matches ? null : "Read back, the room's place does not show the values sent.";
    }

    /// <summary>
    /// One read-back of the room, once, on the connection its write was sent on: the first object answered, or null when
    /// the read fails. It is read on a tracker of its own, so it decides nothing of the write's outcome; a broken session
    /// it meets is carried to the run's tracker - the flag that has the pool discard the connection, never the one that
    /// has it run the write again.
    /// </summary>
    private static PSObject? ReadBackOnce(PowerShell ps, ConnectionErrorTracker run, string command, string identity)
    {
        var own = new ConnectionErrorTracker();
        try
        {
            ps.AddCommand(command)
              .AddParameter("Identity", identity)
              .AddParameter("ErrorAction", "SilentlyContinue");
            return InvokeOptional(ps, own).FirstOrDefault();
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            if (IsConnectionError(ex))
                own.HasConnectionError = true;
            return null;
        }
        finally
        {
            run.HasConnectionError |= own.HasConnectionError;
        }
    }

    /// <summary>
    /// The room's time zone read back once, on the connection it was sent on, after Set-MailboxRegionalConfiguration was
    /// sent and not answered: null when it shows the time zone sent; otherwise what the read showed, as a sentence.
    /// </summary>
    private static string? TimeZoneReadBack(PowerShell ps, ConnectionErrorTracker run, string identity, string timezone)
    {
        var regional = ReadBackOnce(ps, run, "Get-MailboxRegionalConfiguration", identity);
        if (regional is null)
            return "The room's time zone could not be read back.";
        return string.Equals(regional.Properties["TimeZone"]?.Value?.ToString(), timezone, StringComparison.OrdinalIgnoreCase)
            ? null
            : "Read back, the room's time zone is not the one sent.";
    }

    // kd-58 A9. The bulk job's row, with the job's own token - the operator's cancel request, or the host stopping - which
    // reaches the row's steps before Set-Place as the page's activity token does (A8). It passed none (kd-59), so a job's
    // cancel waited for the row to finish before it stopped the batch.
    Task<RoomOperationResult> Jobs.IConferenceRoomBulkOperations.SetRoomMetadataAndListAsync(
        string roomEmail, ValidatedMailbox? room, string city, string building, int capacity,
        string floor, string floorLabel, string displayDevice, string videoDevice,
        string countryOrRegion, string state, string timezone, CancellationToken cancellationToken) =>
        SetRoomMetadataAndListAsync(roomEmail, room, city, building, capacity, floor, floorLabel, displayDevice, videoDevice,
            countryOrRegion, state, timezone, cancellationToken);

    // The bulk job's row hands no authority: its rows are authorised by the job runner.
    Task<RoomOperationResult> Jobs.IConferenceRoomBulkOperations.SetRoomTypeAsync(
        string roomEmail, ValidatedMailbox? room, RoomType roomType, string timezone, string site, string? arbiter, bool removeExistingPermissions) =>
        SetRoomTypeAsync(roomEmail, room, roomType, timezone, site, arbiter, removeExistingPermissions);

    /// <param name="room">The validated room (aud-a2d): the member added, by GUID or proven objectGUID.</param>
    /// <param name="roomPrimary">
    /// The room's primary address as Exchange returned it for <paramref name="room"/> - compared
    /// against the list's members only, never written.
    /// </param>
    /// <param name="roomEmail">The operator's input, for the result only.</param>
    /// <param name="list">The room list resolved, and its on-prem add proven, before any write (aud-a2f).</param>
    /// <param name="directory">
    /// Sweep item 28. The row's directory session - its one credential lookup and directory runspace - which the on-prem add
    /// shares with the row's other AD steps. Null (a call made outside a row) gives the add a session of its own.
    /// </param>
    /// <remarks>
    /// Internal, not private, for the tests (aud-a2p): its message reaches no result the row returns - the row
    /// replaces a success's - so only a direct call can pin it.
    /// </remarks>
    internal async Task<RoomOperationResult> AddToRoomListAsync(
        ValidatedMailbox room, string roomPrimary, string roomEmail, RoomListTarget list, ConferenceRoomDirectorySession? directory = null,
        CommandRecheck? recheck = null)
    {
        // Sweep item 28: the row's directory session; a call made outside a row (the tests) has one of its own.
        using var own = directory is null ? new ConferenceRoomDirectorySession() : null;
        directory ??= own!;
        var result = new RoomOperationResult { Email = roomEmail };
        var (roomListName, exists, isLegacy) = (list.Name, list.Exists, list.IsLegacy);
        // aud-a2q. Whether the cloud add's membership read found the room already on the list, so its success says what
        // happened: the no-op said "Added to room list" as the add did - the claim aud-a2p took out of the on-prem
        // fallback's messages.
        var alreadyInList = false;
        // The room was first seen on the list by the read after this row's add got no answer, or an error that does not
        // say the room was there already: on the list, and who put it there is not known.
        var inListAfterSend = false;
        // A list Exchange reported as synchronized from on-premises - the one whose on-prem add the preflight proved
        // before anything was written - is not asked to take the add in Exchange Online, which refuses a membership
        // write on a synced group: the membership is written on-premises. The add of such a list never rests on that
        // refusal being sent, or on how it reads.
        var addOnPrem = false;
        // The step the operator's permission refused at its ask, when it refused one: nothing from it on was sent.
        string? withheldStage = null;
        // Why the create or the add is not confirmed, when one was sent and not answered (the add: and the list, read
        // again, did not show the room); and whether it was the create. Nothing is sent after it.
        string? notConfirmed = null;
        var createNotConfirmed = false;

        var opResult = await RunAsync((ps, tracker) =>
        {
            // aud-a2m. The list by the Guid it was read with, or - for a list created here - the Guid of the
            // object the creation returned: never found again by its name.
            var listGuid = list.Guid;
            if (!exists)
            {
                // Room lists are created cloud-side (New-DistributionGroup runs against the
                // EXO pool), so NO -OrganizationalUnit is set: Exchange Online does not know
                // on-prem OUs and rejects an on-prem OU path ("organizational unit not found").
                // The list is created in EXO's default location. This makes the room list a
                // cloud-only object (not synced from on-prem like other DLs) - accepted by the
                // owner 2026-06-18.
                _operationTrace?.Step("CreateRoomList", backend: "EXO", command: "New-DistributionGroup", target: roomListName);
                ps.AddCommand("New-DistributionGroup")
                  .AddParameter("Name", roomListName)
                  .AddParameter("RoomList")
                  .AddParameter("ErrorAction", "Stop");
                // The operator's permission, asked again on this thread once the create is built, immediately before it
                // is sent: refused, neither it nor the add is sent.
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    ps.Commands.Clear();
                    withheldStage = $"Create room list '{roomListName}'";
                    return;
                }
                System.Collections.ObjectModel.Collection<PSObject> created;
                // On a tracker of its own, as each write of the row is; its connection flags are carried to the run's.
                var createTracker = new ConnectionErrorTracker();
                try
                {
                    created = Invoke(ps, createTracker);
                }
                catch (Exception ex)
                {
                    // Sent and not answered: whether the list was made is not known, and no list was returned to add the
                    // room to by its GUID - a list is never found again by its name - so the add is not attempted. A
                    // refusal, "already exists" among them, leaves as it did.
                    if (NotAnswered(ex, createTracker) is not { } lost)
                        throw;
                    notConfirmed = lost.NotKnownBecause;
                    createNotConfirmed = true;
                    result.Steps.Add(NotConfirmedStep($"Create room list '{roomListName}'", $"New-DistributionGroup was sent, and {lost.NotKnownBecause} The room was not added to it."));
                    return;
                }
                finally
                {
                    CalendarPermissionService.Carry(createTracker, tracker);
                }
                result.ConfirmedWrite = true;
                result.Steps.Add(new RoomOperationStep { Stage = $"Create room list '{roomListName}'", Success = true });
                listGuid = created.Count == 1 ? ReadListGuid(created[0]) : null;
                result.CreatedRoomListIdentity = listGuid;
            }
            else if (isLegacy)
            {
                result.Steps.Add(new RoomOperationStep { Stage = $"Using legacy room list '{roomListName}'", Success = true });
            }

            // Only a creation that returned no Guid reaches this: the preflight refused an existing list without
            // one, before any write. The create has committed by now, so the row is partial; a re-run reads the
            // list it made, by name, and takes its Guid from that read.
            if (listGuid is null)
                throw new InvalidOperationException($"Exchange returned no GUID for room list '{roomListName}', so the room was not added to it: a list is named only by the GUID Exchange reported for it, never by its name.");

            // Check if already a member - of the whole list (aud-a2h). Without -ResultSize Exchange
            // Online returns only its first 1000 members, so a room past them read as not a member: the
            // add went out for a member the list already held and the row came back partial, Set-Place
            // and the timezone written. The protected-principal expansion reads it the same way.
            var alreadyMember = ReadIsListMember(ps, tracker, listGuid, roomPrimary);
            alreadyInList = alreadyMember;

            if (!alreadyMember && list.TakesOnPremFallback)
            {
                addOnPrem = true;
            }
            else if (!alreadyMember)
            {
                _operationTrace?.Step("AddToRoomList", backend: "EXO", command: "Add-DistributionGroupMember", target: room.Identity);
                ps.AddCommand("Add-DistributionGroupMember")
                  .AddParameter("Identity", listGuid)
                  .AddParameter("Member", room.Identity)
                  .AddParameter("ErrorAction", "Stop");
                // The same ask before the add, after the membership read: refused, the add is not sent.
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    ps.Commands.Clear();
                    withheldStage = $"Add to '{roomListName}'";
                    return;
                }
                var addTracker = new ConnectionErrorTracker();
                try
                {
                    Invoke(ps, addTracker);
                    result.ConfirmedWrite = true;
                    result.Steps.Add(new RoomOperationStep { Stage = $"Add to '{roomListName}'", Success = true });
                }
                catch (Exception addFailure)
                {
                    // The add failed. Exchange Online refuses an add for a member the list already holds, and the
                    // Exchange Online module sends a request again by itself on some server errors, so that refusal
                    // can follow an add its own first try made. The read decides: the list's members are read again,
                    // and a list that holds the room has it - the row is not a failure, the room is not recorded as
                    // added by it, and the step says so with Exchange Online's words. A list that does not show the
                    // room, or could not be read, leaves the failure as it is. A failure whose structure shows that
                    // no answer came back is not told as Exchange Online's answer: the step says the answer was not
                    // received, and what the read shows.
                    // Not on the list, read again: an add sent and not answered - by the rule Room Type's writes are read
                    // by - is not confirmed, never failed; a refusal, and the two the row reads by their words (the room's
                    // own attributes, a list mastered on-premises), leave as they did.
                    var onTheList = RoomIsOnTheListNow(ps, listGuid, roomPrimary);
                    if (onTheList != true)
                    {
                        // The failure's structure is read first: a reply that was lost is not confirmed whatever its
                        // words, and the two wordings are read only of a failure that is not one.
                        var replyLost = ReadFailure(addFailure, addTracker) == FailureReading.AnswerLost;
                        if ((!replyLost && ClassifyRoomListAddFailure(ResolveFailure(addFailure).primary) != RoomListAddAction.Surface)
                            || NotAnswered(addFailure, addTracker) is not { } lost)
                            throw;
                        notConfirmed = $"{lost.NotKnownBecause} " + (onTheList is null
                            ? "The list could not be read again, so whether it holds the room is not known."
                            : "Read again, the list did not show the room.");
                        result.Steps.Add(NotConfirmedStep($"Add to '{roomListName}'", $"Add-DistributionGroupMember was sent, and {notConfirmed}"));
                        return;
                    }
                    alreadyInList = true;
                    var addFailed = ResolveFailure(addFailure).primary.Trim().TrimEnd('.');
                    // The add was sent by GUID, so a refusal that quotes the room or the list reads as one about something
                    // else. It is read again with the names this apply resolved for the two - never what was typed - so
                    // that a refusal naming them is Exchange's answer; one naming anything else stays not known.
                    var answered = IsAnsweredError(addFailure, ["Add-DistributionGroupMember"],
                        [.. addTracker.Sent, .. new[] { roomPrimary, room.PrimarySmtpAddress, roomListName, list.PrimarySmtpAddress, list.Guid, listGuid }.OfType<string>()]);
                    inListAfterSend = ReadFailure(addFailure, addTracker) == FailureReading.AnswerLost || !(answered && RefusedAsAlreadyThere(addFailure));
                    result.Steps.Add(new RoomOperationStep
                    {
                        Stage = $"Already in '{roomListName}'",
                        Success = true,
                        // Exchange's answer that the room is there already is said only of a refusal of that kind; another
                        // refusal is said in Exchange's words, then what the read found; one whose outcome is not known
                        // says that, and what the read showed. None of them is recorded as added by this row.
                        Error = ReadFailure(addFailure, addTracker) == FailureReading.AnswerLost
                            ? $"Add-DistributionGroupMember was sent, and {AnswerNotReceived} ({addFailed}). Read back, the room is on the list. It is not recorded as added by this row."
                            : answered && RefusedAsAlreadyThere(addFailure)
                                ? $"{AlreadyInPlaceLead} Add-DistributionGroupMember failed ({addFailed}), and read back the room is on the list. It is not recorded as added by this row."
                                : answered
                                    ? $"Add-DistributionGroupMember was refused ({addFailed}). Read back, the room is on the list. It is not recorded as added by this row."
                                    : NotAnswered(addFailure, addTracker) is { } sentNotAnswered
                                        ? $"Add-DistributionGroupMember was sent, and {sentNotAnswered.NotKnownBecause} Read back, the room is on the list. It is not recorded as added by this row."
                                        : $"Add-DistributionGroupMember was refused ({addFailed}). Read back, the room is on the list. It is not recorded as added by this row.",
                    });
                }
                finally
                {
                    CalendarPermissionService.Carry(addTracker, tracker);
                }
            }
            else
            {
                result.Steps.Add(new RoomOperationStep { Stage = $"Already in '{roomListName}'", Success = true });
            }
        });

        if (withheldStage is not null && recheck?.Refusal is { } withheld)
            return RoomListWithheld(result, withheldStage, withheld);

        // The create, or the add, was sent and its outcome is not known: never failed, never a success. The row says it.
        if (notConfirmed is not null)
        {
            result.Success = false;
            result.Undetermined = true;
            result.Message = createNotConfirmed
                ? $"whether room list '{roomListName}' was created is not known: {notConfirmed} The room was not added to it."
                : $"whether the room was added to room list '{roomListName}' is not known: {notConfirmed}";
            return result;
        }

        if (!opResult.Success)
        {
            switch (ClassifyRoomListAddFailure(opResult.Message))
            {
                // The room's own AD attributes are wrong (not a room mailbox). An on-prem
                // membership add cannot fix this, so keep the existing guidance and do NOT
                // fall back.
                case RoomListAddAction.AdAttributeFix:
                    result.Success = false;
                    result.Message = opResult.Message;
                    result.AdAttributeFixRequired = true;
                    result.AdAttributeDetail = "Room has incorrect AD attributes (msExchRemoteRecipientType). " +
                        "Recommended: Set msExchRemoteRecipientType to 36 and msExchRecipientDisplayType to -2147481850. " +
                        "Contact an AD administrator to fix this before retrying.";
                    result.Steps.Add(new RoomOperationStep
                    {
                        Stage = "AD attribute check",
                        Success = false,
                        Error = result.AdAttributeDetail
                    });
                    return result;

                // Exchange Online refused the add as one for an on-prem-mastered group, on a list it did not
                // report as synchronized from on-premises: surfaced. Nothing proved an on-prem add could
                // complete, and an on-prem group found by the list's name would not be the list Exchange
                // holds. A list it did report as synchronized is never sent the cloud add.
                case RoomListAddAction.OnPremFallback:
                    result.Success = false;
                    result.Message = $"{opResult.Message} Exchange reported room list '{roomListName}' as not synchronized from on-premises, so the room was not added on-prem instead.";
                    result.Steps.Add(new RoomOperationStep { Stage = "Add to room list", Success = false, Error = result.Message });
                    return result;

                // Any other error: surface as-is, no fallback, no masking.
                default:
                    result.Success = false;
                    result.Message = opResult.Message;
                    result.Steps.Add(new RoomOperationStep { Stage = "Add to room list", Success = false, Error = opResult.Message });
                    return result;
            }
        }

        if (addOnPrem)
        {
            // The membership of a synced list, written on-prem exactly as City/State/Country are, and synced up.
            _operationTrace?.Step("AddToRoomListOnPrem", backend: "AD", command: "Set-ADGroup", target: room.DirectoryObjectGuid ?? roomEmail);
            var (adError, adWritten, adConfirmed, adEnd) = await AddToRoomListViaAdAsync(room, roomEmail, roomListName, list.PrimarySmtpAddress, directory, recheck);
            if (recheck?.Refusal is { } withheldOnPrem)
                return RoomListWithheld(result, $"Add to '{roomListName}' (on-prem)", withheldOnPrem);
            if (adError == null)
            {
                result.Success = true;
                result.WrittenDirectoryObject = adWritten; // null when it was already a member
                result.ConfirmedWrite = adWritten is not null;
                // Confirmed only by the read-back, after the write was refused or erred: no object written,
                // and the detail, with the write's error, on the step and the row.
                result.DirectoryMembershipConfirmed = adConfirmed;
                // Neither a written object nor a confirmed membership is the add's already-a-member no-op,
                // which wrote nothing: its step says the room was already there - the cloud no-op's label,
                // on-prem - and not the add's.
                var alreadyMember = adWritten is null && adConfirmed is null;
                result.Steps.Add(new RoomOperationStep { Stage = alreadyMember ? $"Already in '{roomListName}' (on-prem)" : $"Add to '{roomListName}' (on-prem)", Success = true, Error = adConfirmed });
                // The message says what the add did: only the add whose write put the room there says it was
                // written. The no-op wrote nothing, and a membership confirmed after a refused or failing write
                // is not recorded as this row's. The caller shows a failure's message and replaces a
                // success's, so none of these is shown; each is true if one ever is.
                result.Message = adWritten is not null
                    ? BuildRoomListAddedMessage(roomListName, viaOnPrem: true)
                    : BuildOnPremRoomListNotWrittenMessage(roomListName, confirmedAfterWrite: adConfirmed is not null);
                // A membership the group held before the add was sent - the cloud copy behind it - is already in place,
                // and is recorded as that, as the cloud list's is.
                if (alreadyMember)
                {
                    result.AlreadyInPlace = result.Message;
                    result.AlreadyInPlaceKinds.Add(RoomListMembershipInPlace);
                }
                return result;
            }

            // The write was sent and could not be read back: it may have landed, so it is neither done nor failed.
            if (adEnd == OnPremListAddEnd.NotKnown)
            {
                result.Success = false;
                result.Undetermined = true;
                result.WriteSent = true;
                result.Message = $"whether the room was added to on-prem room list '{roomListName}' is not known: {Sentence(adError)}";
                result.NotKnownCheck = $"Check the membership of room list '{roomListName}' on-premises before re-running.";
                result.Steps.Add(new RoomOperationStep { Stage = $"Add to '{roomListName}' (on-prem)", Success = false, NotConfirmed = true, Error = adError });
                return result;
            }

            result.Success = false;
            result.Message = adError;
            result.RoomListAddNotMade = adEnd == OnPremListAddEnd.NotMade;
            result.Steps.Add(new RoomOperationStep { Stage = $"Add to '{roomListName}' (on-prem)", Success = false, Error = adError });
            return result;
        }

        result.Success = true;
        // The caller shows a failure's message and replaces a success's, so neither is shown today; each is true if one
        // ever is.
        var inListSaid = result.Steps.LastOrDefault(s => s.Stage == $"Already in '{roomListName}'")?.Error;
        result.Message = inListAfterSend && inListSaid is not null
            ? inListSaid
            : alreadyInList
                ? BuildRoomListAlreadyInMessage(roomListName)
                : BuildRoomListAddedMessage(roomListName, viaOnPrem: false);
        // A room on the list that this row did not add is said as that, in the step's own words where it has them: there
        // before the add, or answered by Exchange as there already, it is already in place; first seen by the read after
        // an add that got no answer or another error, it is in place and who put it there is not known.
        if (inListAfterSend)
            result.InPlaceAfterLostReply.Add(RoomListMembershipOf(roomListName));
        else if (alreadyInList)
        {
            result.AlreadyInPlace = inListSaid ?? BuildRoomListAlreadyInMessage(roomListName);
            result.AlreadyInPlaceKinds.Add(RoomListMembershipInPlace);
        }
        return result;
    }

    // A room's membership of a room list, as a result lists it.
    private static string RoomListMembershipOf(string roomListName) => $"the room's membership of room list '{roomListName}'";

    // A room-list step the operator's permission refused at its ask: it and every step after it were not sent, and the
    // result carries the refusal for the row to say.
    private static RoomOperationResult RoomListWithheld(RoomOperationResult result, string stage, WriteRefusal refusal)
    {
        result.Success = false;
        result.RecheckRefusal = refusal;
        result.Message = WithheldBecause(refusal);
        result.Steps.Add(new RoomOperationStep { Stage = stage, Success = false, Error = result.Message });
        return result;
    }

    // Whether a room list's members include the room. Compared with the address Exchange returned
    // for the validated room, not the typed string (aud-a2d): an alias typed for a room already on
    // the list used to read as "not a member". The add and the room-list preflight both ask this,
    // so they cannot disagree about whether the add will write anything (aud-a2f).
    private static bool IsListMember(IEnumerable<PSObject> members, string roomPrimary) =>
        members.Any(m =>
            string.Equals(m.Properties["PrimarySmtpAddress"]?.Value?.ToString(), roomPrimary, StringComparison.OrdinalIgnoreCase));

    // Whether the room is on the list, asked of the whole list, by the Guid it was read with (aud-a2h, aud-a2m): the one
    // read the add's own check, the room-list preflight and the read after a failed add all make.
    private static bool ReadIsListMember(PowerShell ps, ConnectionErrorTracker tracker, string listGuid, string roomPrimary)
    {
        ps.AddCommand("Get-DistributionGroupMember")
          .AddParameter("Identity", listGuid)
          .AddParameter("ResultSize", "Unlimited")
          .AddParameter("ErrorAction", "SilentlyContinue");
        return IsListMember(InvokeOptional(ps, tracker), roomPrimary);
    }

    // The list's members read again after an add that failed, the whole list by its Guid as the add's own check reads
    // it: true when the list holds the room now, false when it does not, null when it could not be read - any error of
    // the read, which is read on a tracker of its own (the failed add's is the row's).
    private static bool? RoomIsOnTheListNow(PowerShell ps, string listGuid, string roomPrimary)
    {
        try
        {
            ps.AddCommand("Get-DistributionGroupMember")
              .AddParameter("Identity", listGuid)
              .AddParameter("ResultSize", "Unlimited")
              .AddParameter("ErrorAction", "Stop");
            return IsListMember(Invoke(ps, new ConnectionErrorTracker()), roomPrimary);
        }
        catch (Exception)
        {
            ps.Commands.Clear();
            return null;
        }
    }

    // aud-a2f. Whether the room is already on the list, read before any write. Read-only: safe to retry.
    // The whole list, as the add reads it (aud-a2h): Exchange Online's default page is 1000 members,
    // and a synced room past it was refused for want of an on-prem proof the add would not have needed.
    // By the list's Guid, as the add reads it (aud-a2m). kd-58 A8 (E3): before Set-Place - the room-list preflight is its one
    // caller - so it takes the caller's cancel: its wait for a connection and its one command.
    private Task<bool> IsOnRoomListAsync(string listGuid, string roomPrimary, CancellationToken cancellationToken) =>
        RunPooledReadAsync((ps, tracker) => ReadIsListMember(ps, tracker, listGuid, roomPrimary), cancellationToken, allowRetry: true);

    // -------------------------------------------------------------------------
    // Room Type - full 6-type implementation matching PS script
    // -------------------------------------------------------------------------

    /// <param name="roomEmail">The operator's input, for the result and messages only.</param>
    /// <param name="room">
    /// The room the room binder bound (aud-a2d): every cmdlet below takes its GUID and the
    /// calendar folder is <c>&lt;GUID&gt;:\&lt;folder&gt;</c>. Null refuses before anything is read.
    /// </param>
    public async Task<RoomOperationResult> SetRoomTypeAsync(
        string roomEmail, ValidatedMailbox? room, RoomType roomType, string timezone,
        string site = "none", string? arbiter = null,
        bool removeExistingPermissions = false, WriteAuthority? authority = null)
    {
        var result = new RoomOperationResult { Email = roomEmail };

        // The operator's permission, asked again on the issuing thread immediately before each write the apply sends -
        // after the room's reads, each command built first: a refusal sends that write and none after it. None for a
        // queued job's row, which the job runner authorises.
        var recheck = RecheckOf(authority);

        // aud-a2w. The four refusals before any write - no validated room, an invalid time zone, the recipient refused, the
        // module's groups unconfigured - are logged as the Finder row's are (aud-a2v): once, at Warning, where the path
        // refuses, naming the room as typed and the refusal. They reached only the result and the audit. And each message
        // but the validated-mailbox one, which says so already, ends " Nothing was written." - the module's one rule for a
        // refusal decided before any write.
        if (room is null)
        {
            result.Success = false;
            result.Message = ValidatedMailbox.Refusal(roomEmail);
            _logger.LogWarning("Room Type apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, result.Message);
            return result;
        }

        if (!string.IsNullOrWhiteSpace(timezone))
        {
            try { TimeZoneInfo.FindSystemTimeZoneById(timezone); }
            catch (TimeZoneNotFoundException)
            {
                var refusal = $"Invalid timezone: '{timezone}'.";
                result.Success = false;
                result.Message = $"{refusal} Nothing was written.";
                _logger.LogWarning("Room Type apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
                return result;
            }
        }

        // aud-a2y. The room read throws when Exchange returns another mailbox or none (ReadValidatedMailbox) or a cmdlet
        // fails, and nothing logged that on this path either: the pool rethrows it, and the page's catch, like the bulk
        // row's, audits and notifies but writes no log line. So it is logged here as the Finder row's read is (aud-a2w) -
        // once, at Warning, nothing having been written - and rethrown as it was, so the outcome and the callers' audit and
        // notification are unchanged.
        string? recipientError;
        try
        {
            (_, recipientError) = await ValidateRoomRecipientAsync(room, roomEmail);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Room Type apply for {Room}: reading the room failed; nothing was written: {Error}", roomEmail, ex.Message);
            throw;
        }
        if (recipientError != null)
        {
            result.Success = false;
            result.Message = $"{recipientError} Nothing was written.";
            _logger.LogWarning("Room Type apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, recipientError);
            return result;
        }

        // Fail closed before any EXO mutation: the required group addresses come from module
        // config (no hardcoded defaults). Applying empty group values would send -User "" /
        // -BookInPolicy [""] to EXO and fail per-room mid-operation, risking partial calendar
        // state. Abort cleanly with an actionable message instead.
        var missingGroups = FindMissingRequiredGroups(key => _moduleConfig.GetValue(ModuleId, key));
        if (missingGroups.Count > 0)
        {
            var refusal = $"Conference Rooms module is not configured. Set {string.Join(", ", missingGroups)} in Module Config.";
            result.Success = false;
            result.Message = $"{refusal} Nothing was written.";
            _logger.LogWarning("Room Type apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
            return result;
        }

        // Where the room type tag is written is decided by what Exchange reported of the room when it was bound: a room
        // synchronized from on-premises holds it on its Active Directory account, where Exchange Online cannot write it;
        // any other room holds it in Exchange Online. A sync state that was not read is neither, and refuses.
        if (room.Synced is not { } synced)
        {
            var refusal = $"Whether '{roomEmail}' is synchronized from on-premises could not be read, so it is not known where its room type must be written.";
            result.Success = false;
            result.Message = $"{refusal} Nothing was written.";
            result.RefusedBeforeWrite = SyncStateRefusalStep;
            _logger.LogWarning("Room Type apply for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
            return result;
        }

        // A synced room: what its on-premises writes need, and can be found out without writing, is found out here,
        // before the first Exchange Online write. The tag is the label of the configuration the Exchange Online steps
        // write, so where it is written must be proven before any of them is sent: the module's AD credential, the
        // room's validated AD object, and that object read through the server the write will use - any of them
        // wanting refuses the apply, with nothing written. The mail tip is one part of the apply and labels nothing:
        // what it needs of on-premises Exchange - the server setting, a session opened with that same credential, and
        // the one recipient on-premises Exchange holds under the room's validated AD object, whose mail tip there the
        // same read reports - refuses nothing. Found wanting, the room's mail tip there was not read: the mail tip is
        // the part that is not checked, and the rest of the apply goes on. A room that is not synced asks for none of it.
        // Where no on-premises Exchange server is set at all, the mail tip of a synced room is not something this
        // deployment reads or writes: it is not managed here, which is not a mail tip that could not be read, and
        // on-premises Exchange is not asked. Decided from the setting alone, as it is when the apply runs.
        using var directory = new ConferenceRoomDirectorySession();
        string? adServer = null;
        OnPremRecipient? onPremRecipient = null;
        string? onPremTipProblem = null;
        var tipNotManaged = synced && string.IsNullOrWhiteSpace(_onPremServerUri);
        if (synced)
        {
            var (preflightError, server) = await PreflightDirectoryWriteAsync(room, roomEmail, RoomTypeWords,
                $"Set-ADUser room type preflight for {roomEmail}", RoomTypeNoDirectoryObject(roomEmail), directory, CancellationToken.None);
            if (preflightError != null)
            {
                result.Success = false;
                result.Message = preflightError;
                result.RefusedBeforeWrite = OnPremPreflightRefusalStep;
                result.Steps.Add(new RoomOperationStep { Stage = "Room type on-premises preflight", Success = false, Error = preflightError });
                return result;
            }
            adServer = server;

            if (!tipNotManaged)
                (onPremRecipient, onPremTipProblem) = await PreflightOnPremMailTipAsync(room, roomEmail, adServer, directory);
        }

        var arbiterGroup = arbiter ?? ArbiterGroup;
        var customAttr9 = BuildCustomAttribute9(roomType, site);
        var mailTip = GetMailTipForType(roomType, site);
        var additionalResponse = GetAdditionalResponseForType(roomType, site);

        // What the apply does with the room's mail tip, decided from the tip the room holds on the side it is written on
        // (PlanMailTip): the type's tip is set over whatever is there, and a type with none clears the room's only when
        // it is one a room type sets. A synced room's is written on-premises, after the Exchange Online steps, and what
        // it holds there is what the pre-check's read of its on-premises recipient reported - the read that bound the
        // recipient. A synced room whose mail tip could not be read there has nothing decided for it: it is not checked,
        // whatever Exchange Online's copy of the tip shows. A room that is not synced is decided inside the apply, from
        // the apply's own read of the room.
        var tipPlan = onPremRecipient is null ? null
            : PlanMailTip(roomType, site, onPremRecipient.MailTip, onPremRecipient.MailTipReported, onPremises: true);
        // Why a synced room's mail tip on-premises is not known, when it is not: on-premises Exchange could not be used
        // for the room; or it returned the room without a mail tip value, and the type has no mail tip of its own to
        // set over whatever the room holds. Either way the room may hold the tip of a type it no longer has.
        var tipUnread = tipNotManaged ? null
            : onPremTipProblem ?? (tipPlan is { Action: RoomMailTipAction.NotRead } ? OnPremReturnedNoMailTipValue : null);
        if (tipNotManaged)
            tipPlan = new RoomMailTipChange(RoomMailTipAction.NotManaged, null, MailTipText(mailTip), OnPremises: true);
        else if (tipUnread is not null)
            tipPlan = new RoomMailTipChange(RoomMailTipAction.NotChecked, null, null, OnPremises: true);
        result.MailTip = tipPlan;
        var writesOnPremMailTip = tipPlan is { Writes: true };
        // A mail tip write that is planned is not made until it is known to be: every way out before it is settled
        // leaves it so. One that was not checked leaves whether a change was due not known, and one that is not managed
        // here is that, on every way out.
        if (writesOnPremMailTip)
            result.MailTipOutcome = RoomMailTipOutcome.NotMade;
        else if (tipNotManaged)
            result.MailTipOutcome = RoomMailTipOutcome.NotManaged;
        else if (tipUnread is not null)
            result.MailTipOutcome = RoomMailTipOutcome.NotKnown;

        // The copy of the mail tip Exchange Online shows of a synced room whose mail tip was not read on-premises -
        // whether it was reported, and its text - as the result quotes it: information, which can be behind what the
        // room holds on-premises, and decides nothing.
        (bool Reported, string? Text)? exchangeOnlineShows = null;

        // What became of a mail tip the room held in Exchange Online, once it is known: said in the result, whatever
        // the apply's outcome.
        string? tipNote = null;

        // What the apply sends to Exchange Online, in the order it is sent, so that an apply that stops part-way can say
        // what was written before it stopped and what was not. Nothing of a synced room's tag or mail tip is among it:
        // both are written on-premises. It is planned inside the apply, once the room's own read has said what this run
        // will send: a write this run would never have sent is never listed as not written.
        var sent = new WriteLedger();
        var removesExisting = removeExistingPermissions || roomType == RoomType.CEO;

        // Where the apply stopped sending, when a write was refused that the rest depends on, or was sent and not answered:
        // the write; what it stopped on - a refusal's own words, or why the outcome is not known (no answer came back, or
        // an error did that does not show it) with the failure's words; and whether the write's outcome is not known.
        // Nothing is sent after it. A write sent and not answered is never told as not written.
        (string At, string Error, bool Unanswered)? stopped = null;

        var opResult = await RunAsync((ps, tracker) =>
        {
            // Step 1: Read the validated room back by its GUID, refusing unless Exchange returns that
            // mailbox (aud-a2d). Every step below writes room.Identity; this resolved the typed
            // string and wrote its primary address, which Exchange resolved again per cmdlet.
            _operationTrace?.Step("ResolveRoom", backend: "EXO", command: "Get-Mailbox", target: room.Identity);
            var mailbox = ReadValidatedMailbox(ps, tracker, room);
            result.Steps.Add(new RoomOperationStep { Stage = "Resolve room", Success = true });
            // A room that is not synced holds its mail tip in Exchange Online: what the apply does with it is decided
            // here, from the tip this read reported.
            if (!synced)
            {
                var held = mailbox.Properties["MailTip"];
                result.MailTip = tipPlan = PlanMailTip(roomType, site, held?.Value?.ToString(), held is not null, onPremises: false);
                if (tipPlan.Writes)
                    result.MailTipOutcome = RoomMailTipOutcome.NotMade;
            }
            else if (tipUnread is not null || tipNotManaged)
            {
                // What the room holds on-premises is not known, or is not managed here. The copy of the mail tip this
                // read shows is kept to be quoted, as a copy: nothing is planned from it.
                var shown = mailbox.Properties["MailTip"];
                exchangeOnlineShows = (shown is not null, MailTipText(shown?.Value?.ToString()));
            }

            // The plan, before the first write. A room that is not synced has its tag written here, with the type's
            // mail tip when it has one; for a type with none, the clearing of a mail tip is planned only where the room
            // holds one a room type sets - no other is cleared, and a room read as holding none has nothing to clear.
            var tagWrite = mailTip != null ? "the room type tag and the mail tip" : "the room type tag";
            var clearsMailTip = !synced && tipPlan is { Action: RoomMailTipAction.Clear };
            if (removesExisting)
                sent.Plan(ExistingPermissionsRemoval);
            sent.Plan(BookingPolicy);
            if (!synced)
                sent.Plan(tagWrite);
            if (clearsMailTip)
                sent.Plan(MailTipClearing);
            sent.Plan(CalendarPermissions);
            if (!string.IsNullOrWhiteSpace(timezone))
            {
                sent.Plan(TimeZoneWrite);
                sent.Plan(WorkingHoursWrite);
            }

            // Get calendar folder name - of the validated room
            _operationTrace?.Step("GetCalendarFolder", backend: "EXO", command: "Get-MailboxFolderStatistics", target: room.Identity);
            ps.AddCommand("Get-MailboxFolderStatistics")
              .AddParameter("Identity", room.Identity)
              .AddParameter("ErrorAction", "Stop");
            var folderStats = Invoke(ps, tracker);
            var calFolder = folderStats
                .FirstOrDefault(f => f.Properties["FolderType"]?.Value?.ToString() == "Calendar");
            var calFolderName = calFolder?.Properties["Name"]?.Value?.ToString() ?? "Calendar";
            var calFolderPath = $"{room.Identity}:\\{calFolderName}";
            result.Steps.Add(new RoomOperationStep { Stage = "Get calendar folder", Success = true });

            // Step 2: Resolve arbiter group. Its display name, when this read returned one, is kept: Exchange Online
            // may quote the group by it, where the permission's commands name it by its address. No other grantee is
            // read here, so no other name is held.
            string arbiterEmail = arbiterGroup;
            string[] arbiterEchoedAs = [];
            try
            {
                ps.AddCommand("Get-Recipient")
                  .AddParameter("Identity", arbiterGroup)
                  .AddParameter("ErrorAction", "SilentlyContinue");
                var arbResult = InvokeOptional(ps, tracker).FirstOrDefault();
                if (arbResult != null)
                {
                    arbiterEmail = arbResult.Properties["PrimarySmtpAddress"]?.Value?.ToString() ?? arbiterGroup;
                    if (arbResult.Properties["DisplayName"]?.Value?.ToString() is { Length: > 1 } displayName)
                        arbiterEchoedAs = [displayName];
                }
            }
            catch { /* use raw value */ }

            // Step 3: Remove existing permissions if requested (always for CEO).
            // Errors must surface: a CEO conversion that reports success while old
            // Editor grants survive would leave unauthorized access to the CEO
            // calendar. Each removal's own answer is read: a refusal is that
            // removal's error, and one sent and not answered stops the apply.
            if (removesExisting)
            {
                _operationTrace?.Step("RemoveExistingPermissions", backend: "EXO", command: "Remove-MailboxFolderPermission", target: calFolderPath);
                sent.Begin(ExistingPermissionsRemoval);
                var removalErrors = new List<string>();
                // The entries Exchange Online answered are not there, and that the folder, listed again, no longer
                // holds: gone without this apply having removed them.
                var alreadyGone = new List<string>();
                var removed = 0;
                var toRemove = 0;
                (string User, string Error)? unansweredRemoval = null;
                // The operator's permission refused a removal at its ask: it and every one after it were not sent.
                var removalWithheld = false;
                // The removals sent and not taken before it, said apart from those not attempted.
                var notRemoved = 0;
                try
                {
                    ps.AddCommand("Get-MailboxFolderPermission")
                      .AddParameter("Identity", calFolderPath);
                    var existingPerms = InvokeBestEffort(ps, tracker, out var readErrors);
                    removalErrors.AddRange(readErrors);
                    var users = existingPerms
                        .Select(FolderUser)
                        .Where(user => !user.Equals("Default", StringComparison.OrdinalIgnoreCase)
                            && !user.Equals("Anonymous", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    toRemove = users.Count;
                    foreach (var user in users)
                    {
                        ps.AddCommand("Remove-MailboxFolderPermission")
                          .AddParameter("Identity", calFolderPath)
                          .AddParameter("User", user)
                          .AddParameter("Confirm", false);
                        var removal = SendWrite(ps, tracker, CalendarPermissionService.AnsweredNoPermissionEntry, recheck, sent);
                        if (removal.Answer == WriteAnswer.Taken)
                        {
                            removed++;
                            continue;
                        }
                        if (removal.Answer == WriteAnswer.Withheld)
                        {
                            removalErrors.Add($"{user}: {removal.Error}");
                            removalWithheld = true;
                            break;
                        }

                        // Exchange Online answered that the user holds no entry on the folder - of an entry the folder
                        // listed a moment ago. The Exchange Online module sends a request again by itself on some
                        // server errors, so that answer can follow a removal its own first try made. The read decides:
                        // the folder is listed again, and an entry it no longer holds is gone - not removed by this
                        // apply, and not left in place. One it still holds was not removed, and one it could not be
                        // asked about is not known to be gone: a room is never told as rid of an earlier holder's
                        // entry on Exchange Online's answer alone.
                        if (removal.Named)
                        {
                            var listedAgain = FolderEntryHolders(ps, tracker, calFolderPath);
                            if (listedAgain is not null && !listedAgain.Contains(user, StringComparer.OrdinalIgnoreCase))
                            {
                                alreadyGone.Add($"no calendar permission of {user} ({removal.Said.Trim().TrimEnd('.')})");
                                continue;
                            }

                            // Not listed again, whether the entry is gone is not known: its own outcome, and the session
                            // is not asked for the removals after it, as for one sent and not answered.
                            if (listedAgain is null)
                            {
                                var notKnown = $"{Sentence(removal.Said)} The folder could not be listed again, so whether the entry is gone is not known.";
                                removalErrors.Add($"{user}: {notKnown}");
                                unansweredRemoval = (user, notKnown);
                                break;
                            }

                            removalErrors.Add($"{user}: {Sentence(removal.Said)} Listed again, the folder still holds the entry.");
                            notRemoved++;
                            continue;
                        }

                        removalErrors.Add($"{user}: {removal.Said}");
                        // A removal sent and not answered: the session is not asked for the ones after it.
                        if (removal.Answer == WriteAnswer.Unanswered)
                        {
                            unansweredRemoval = (user, removal.StoppedOn);
                            break;
                        }
                        notRemoved++;
                    }
                }
                catch (Exception ex)
                {
                    removalErrors.Add(ex.Message);
                }
                result.Steps.Add(BuildPermissionRemovalStep(removalErrors, alreadyGone));
                if (unansweredRemoval is { } unanswered)
                {
                    sent.Settle(ExistingPermissionsRemoval,
                        removed > 0 ? $"the removal of {removed} existing calendar permission(s)" : null,
                        notRemoved > 0 ? $"the removal of {notRemoved} existing calendar permission(s)" : null,
                        $"the removal of the existing calendar permission of {unanswered.User}", alreadyGone,
                        notAttempted: toRemove - removed - alreadyGone.Count - notRemoved > 1 ? "the removal of the other existing calendar permissions" : null);
                    stopped = (ExistingPermissionsRemoval, unanswered.Error, true);
                    return;
                }
                if (removalWithheld)
                {
                    // The removals Exchange Online took stand and are said; the rest were not attempted.
                    sent.Settle(ExistingPermissionsRemoval,
                        removed > 0 ? $"the removal of {removed} existing calendar permission(s)" : null,
                        notRemoved > 0 ? $"the removal of {notRemoved} existing calendar permission(s)" : null,
                        withheld: removed > 0 || alreadyGone.Count > 0 || notRemoved > 0 ? "the removal of the other existing calendar permissions" : ExistingPermissionsRemoval,
                        alreadyInPlace: alreadyGone);
                    stopped = (ExistingPermissionsRemoval, removalErrors[^1], false);
                    return;
                }
                // Nothing to remove and no error is neither a write nor a failure; a removal that failed part-way wrote
                // the removals Exchange Online took and not the rest. An entry that was gone already is listed apart:
                // this apply did not remove it, and it is not left in place.
                if (removalErrors.Count == 0)
                    sent.Settle(ExistingPermissionsRemoval,
                        removed == 0 ? null : alreadyGone.Count == 0 ? ExistingPermissionsRemoval : $"the removal of {removed} existing calendar permission(s)",
                        null, alreadyInPlace: alreadyGone);
                else
                    sent.Settle(ExistingPermissionsRemoval,
                        removed > 0 ? $"the removal of {removed} existing calendar permission(s)" : null,
                        removed > 0 || alreadyGone.Count > 0 ? "the removal of the other existing calendar permissions" : ExistingPermissionsRemoval,
                        alreadyInPlace: alreadyGone);
            }

            // Step 4: Calendar processing settings
            sent.Begin(BookingPolicy);
            _operationTrace?.Step("SetCalendarProcessing", backend: "EXO", command: "Set-CalendarProcessing", target: room.Identity);
            var procCmd = ps.AddCommand("Set-CalendarProcessing")
              .AddParameter("Identity", room.Identity)
              .AddParameter("AllowConflicts", false)
              .AddParameter("AutomateProcessing", "AutoAccept")
              .AddParameter("DeleteSubject", true)
              .AddParameter("AddOrganizerToSubject", true)
              .AddParameter("DeleteNonCalendarItems", true)
              .AddParameter("DeleteAttachments", true)
              .AddParameter("AllowRecurringMeetings", true)
              .AddParameter("MaximumDurationInMinutes", 0)
              .AddParameter("EnforceSchedulingHorizon", true)
              .AddParameter("DeleteComments", false)
              .AddParameter("ErrorAction", "Stop");

            ApplyTypeSpecificProcessingSettings(procCmd, roomType, site,
                arbiterEmail, ExecCoordinatorsGroup);

            // The booking policy is what the rest of the apply configures a room for: refused, or sent and not answered,
            // the apply stops here.
            var booking = SendWrite(ps, tracker, recheck: recheck, ledger: sent);
            if (booking.Answer != WriteAnswer.Taken)
            {
                sent.Settle(BookingPolicy, booking.Answer);
                stopped = (BookingPolicy, booking.StoppedOn, booking.Answer == WriteAnswer.Unanswered);
                return;
            }
            result.Steps.Add(new RoomOperationStep { Stage = "Set-CalendarProcessing", Success = true });
            sent.Wrote(BookingPolicy);

            // Step 5: CustomAttribute9 (the room type tag) + MailTip on the cloud mailbox, for a room that is not
            // synchronized from on-premises. A refusal does not stop the apply: it is a failed step that names what was
            // not set. Sent with -ErrorAction Stop, so a refusal is thrown and the write's answer takes the throw for the
            // step's error: an error suppressed by SilentlyContinue leaves no record to take, and the step would read as
            // done. A write sent and not answered stops the apply. A type that has a mail tip sets it in the write that
            // sets the tag. A type that has none sends the tag alone: a mail tip there is to clear is cleared by a
            // command of its own, after the tag - two commands, because one command is taken or refused whole, and a
            // refusal of the clearing must fail the clearing and neither un-write nor fail the tag. Nothing is sent here
            // for a synced room: Exchange Online refuses its tag and its mail tip alike, the directory being their
            // master, so both are written on-premises once these steps have run - the mail tip through on-premises
            // Exchange (Step 9), the tag on the room's AD account (Step 10).
            if (!synced)
            {
                sent.Begin(tagWrite);
                _operationTrace?.Step("SetMailbox", backend: "EXO", command: "Set-Mailbox", target: room.Identity);
                var tagCommand = ps.AddCommand("Set-Mailbox")
                  .AddParameter("Identity", room.Identity)
                  .AddParameter("CustomAttribute9", customAttr9);
                if (mailTip != null)
                    tagCommand.AddParameter("MailTip", mailTip);
                tagCommand.AddParameter("ErrorAction", "Stop");
                var tagAnswer = SendWrite(ps, tracker, recheck: recheck, ledger: sent);

                var tagStage = mailTip != null ? TagAndMailTipStage : TagStage;
                result.Steps.Add(tagAnswer.Answer == WriteAnswer.Taken
                    ? new RoomOperationStep { Stage = tagStage, Success = true }
                    : new RoomOperationStep
                    {
                        Stage = tagStage,
                        Success = false,
                        NotConfirmed = tagAnswer.Answer == WriteAnswer.Unanswered,
                        Error = tagAnswer.Answer == WriteAnswer.Unanswered
                            ? (mailTip != null
                                ? "Whether the room type tag (CustomAttribute9) and the mail tip were set is not known: "
                                : "Whether the room type tag (CustomAttribute9) was set is not known: ") + tagAnswer.NotKnownBecause
                            : (mailTip != null
                                ? "The room type tag (CustomAttribute9) and the mail tip were not set: "
                                : "The room type tag (CustomAttribute9) was not set: ") + tagAnswer.Said
                    });
                sent.Settle(tagWrite, tagAnswer.Answer);
                // The type's mail tip goes in the tag's write: what became of that write is what became of the tip.
                if (mailTip != null)
                    result.MailTipOutcome = MailTipOutcomeOf(tagAnswer.Answer);
                if (tagAnswer.Answer is WriteAnswer.Unanswered or WriteAnswer.Withheld)
                {
                    stopped = (tagWrite, tagAnswer.StoppedOn, tagAnswer.Answer == WriteAnswer.Unanswered);
                    return;
                }

                // What became of the mail tip the room held: a different one the type's was set over is named, with its
                // replacement; one no room type sets is left in place, and quoted; one that was not reported is not
                // cleared, and that is a failed step - the room may still hold the tip of a type it no longer has.
                if (tagAnswer.Answer == WriteAnswer.Taken && tipPlan is { Action: RoomMailTipAction.Replace })
                    tipNote = $"The room's mail tip {SaidTip(tipPlan.Previous)} was replaced with {SaidTip(tipPlan.New)}.";
                else if (tipPlan is { Action: RoomMailTipAction.Leave })
                    tipNote = $"The room's mail tip {SaidTip(tipPlan.Previous)} was left in place: {MailTipNotRecognised}.";
                else if (tipPlan is { Action: RoomMailTipAction.NotRead })
                {
                    // A mail tip Exchange Online did not report is not cleared: nothing is sent for it, and that is
                    // recorded now, whatever the apply comes to after it.
                    result.Steps.Add(new RoomOperationStep { Stage = MailTipStage, Success = false, Error = MailTipNotReported("Exchange Online") });
                    sent.NotSent(MailTipInExchangeOnline);
                }

                if (clearsMailTip)
                {
                    sent.Begin(MailTipClearing);
                    _operationTrace?.Step("ClearMailTip", backend: "EXO", command: "Set-Mailbox", target: room.Identity);
                    ps.AddCommand("Set-Mailbox")
                      .AddParameter("Identity", room.Identity)
                      .AddParameter("MailTip", null)
                      .AddParameter("ErrorAction", "Stop");
                    var clearing = SendWrite(ps, tracker, recheck: recheck, ledger: sent);

                    result.Steps.Add(clearing.Answer == WriteAnswer.Taken
                        ? new RoomOperationStep { Stage = MailTipStage, Success = true }
                        : new RoomOperationStep
                        {
                            Stage = MailTipStage,
                            Success = false,
                            NotConfirmed = clearing.Answer == WriteAnswer.Unanswered,
                            Error = clearing.Answer == WriteAnswer.Unanswered
                                ? "Whether the room's mail tip was cleared is not known: " + clearing.NotKnownBecause
                                : "The room's mail tip was not cleared: " + clearing.Said
                        });
                    sent.Settle(MailTipClearing, clearing.Answer);
                    result.MailTipOutcome = MailTipOutcomeOf(clearing.Answer);
                    if (clearing.Answer is WriteAnswer.Unanswered or WriteAnswer.Withheld)
                    {
                        stopped = (MailTipClearing, clearing.StoppedOn, clearing.Answer == WriteAnswer.Unanswered);
                        return;
                    }
                    if (clearing.Answer == WriteAnswer.Taken)
                        tipNote = $"The room's mail tip {SaidTip(tipPlan!.Previous)}, one a room type sets, was cleared.";
                }
            }

            // Step 6: Calendar folder permissions
            sent.Begin(CalendarPermissions);
            _operationTrace?.Step("SetCalendarPermissions", backend: "EXO", command: "Set-MailboxFolderPermission", target: calFolderPath);
            var (permissionsSet, permissionsTotal, unansweredPermission, permissionsAlready, permissionsAfterLost, withheldPermission, permissionsRefused) = SetCalendarPermissionsForType(ps, tracker, calFolderPath, roomType, site,
                arbiterEmail, arbiterEchoedAs, result, recheck, sent);

            // Step 7: ExecConfCoordinators for all non-CEO rooms
            if (roomType != RoomType.CEO)
            {
                permissionsTotal++;
                if (unansweredPermission is null && withheldPermission is null)
                {
                    var coordinators = SetCalendarPermission(ps, tracker, calFolderPath, ExecCoordinatorsGroup, "Editor", result, recheck: recheck, ledger: sent);
                    if (coordinators.AlreadyInPlace is { } inPlace)
                        permissionsAlready.Add(inPlace);
                    else if (coordinators.AfterLostReply)
                        permissionsAfterLost.Add(PermissionOf(ExecCoordinatorsGroup));
                    else if (coordinators.Answer == WriteAnswer.Taken)
                        permissionsSet++;
                    else if (coordinators.Answer == WriteAnswer.Refused)
                        permissionsRefused++;
                    if (coordinators.Answer == WriteAnswer.Unanswered)
                        unansweredPermission = (ExecCoordinatorsGroup, coordinators.Error!);
                    if (coordinators.Answer == WriteAnswer.Withheld)
                        withheldPermission = coordinators.Error;
                }
            }
            if (withheldPermission is { } permissionWithheld)
            {
                // The operator's permission refused a calendar permission at its ask: the ones written before it stand
                // and are said, and it and every one after it were not attempted.
                var notAttempted = permissionsTotal - permissionsSet - permissionsAlready.Count - permissionsAfterLost.Count - permissionsRefused;
                sent.Settle(CalendarPermissions,
                    permissionsSet > 0 ? $"{permissionsSet} of the {permissionsTotal} calendar permissions" : null,
                    permissionsRefused > 0 ? $"{permissionsRefused} of the {permissionsTotal} calendar permissions" : null,
                    withheld: permissionsSet > 0 || permissionsAlready.Count > 0 || permissionsAfterLost.Count > 0 || permissionsRefused > 0 ? $"the other {notAttempted} calendar permission(s)" : CalendarPermissions,
                    alreadyInPlace: permissionsAlready, afterLostReply: permissionsAfterLost);
                stopped = (CalendarPermissions, permissionWithheld, false);
                return;
            }
            // A permission that is in place by Exchange Online's answer and the read after it is listed apart: not among
            // those this apply wrote, and not among those that were not written.
            if (unansweredPermission is { } notAnswered)
            {
                // A permission sent and not answered: the session is not asked for the ones after it. Those Exchange
                // Online refused before it and those never sent are said apart.
                var notSent = permissionsTotal - permissionsSet - permissionsAlready.Count - permissionsAfterLost.Count - permissionsRefused - 1;
                sent.Settle(CalendarPermissions,
                    permissionsSet > 0 ? $"{permissionsSet} of the {permissionsTotal} calendar permissions" : null,
                    permissionsRefused > 0 ? $"{permissionsRefused} of the {permissionsTotal} calendar permissions" : null,
                    PermissionOf(notAnswered.User), permissionsAlready,
                    notAttempted: notSent > 0 ? $"the other {notSent} calendar permission(s)" : null, afterLostReply: permissionsAfterLost);
                stopped = (CalendarPermissions, notAnswered.Error, true);
                return;
            }
            var permissionsFailed = permissionsTotal - permissionsSet - permissionsAlready.Count - permissionsAfterLost.Count;
            sent.Settle(CalendarPermissions,
                permissionsSet == permissionsTotal ? CalendarPermissions : permissionsSet > 0 ? $"{permissionsSet} of the {permissionsTotal} calendar permissions" : null,
                permissionsFailed == 0 ? null : permissionsSet > 0 || permissionsAlready.Count > 0 || permissionsAfterLost.Count > 0 ? $"the other {permissionsFailed} calendar permission(s)" : CalendarPermissions,
                alreadyInPlace: permissionsAlready, afterLostReply: permissionsAfterLost);

            // Step 8: Timezone + WorkDays
            if (!string.IsNullOrWhiteSpace(timezone))
            {
                sent.Begin(TimeZoneWrite);
                _operationTrace?.Step("SetTimezone", backend: "EXO", command: "Set-MailboxRegionalConfiguration", target: room.Identity);
                ps.AddCommand("Set-MailboxRegionalConfiguration")
                  .AddParameter("Identity", room.Identity)
                  .AddParameter("TimeZone", timezone)
                  .AddParameter("ErrorAction", "Stop");
                var zone = SendWrite(ps, tracker, recheck: recheck, ledger: sent);
                if (zone.Answer != WriteAnswer.Taken)
                {
                    sent.Settle(TimeZoneWrite, zone.Answer);
                    stopped = (TimeZoneWrite, zone.StoppedOn, zone.Answer == WriteAnswer.Unanswered);
                    return;
                }
                sent.Wrote(TimeZoneWrite);

                sent.Begin(WorkingHoursWrite);
                ps.AddCommand("Set-MailboxCalendarConfiguration")
                  .AddParameter("Identity", room.Identity)
                  .AddParameter("WorkingHoursTimeZone", timezone)
                  .AddParameter("WorkDays", "None")
                  .AddParameter("ErrorAction", "Stop");
                var hours = SendWrite(ps, tracker, recheck: recheck, ledger: sent);
                if (hours.Answer != WriteAnswer.Taken)
                {
                    sent.Settle(WorkingHoursWrite, hours.Answer);
                    stopped = (WorkingHoursWrite, hours.StoppedOn, hours.Answer == WriteAnswer.Unanswered);
                    return;
                }
                sent.Wrote(WorkingHoursWrite);
                result.Steps.Add(new RoomOperationStep { Stage = "Set-Timezone/WorkDays", Success = true });
            }
        });

        if (!opResult.Success || stopped is not null)
        {
            result.Success = false;
            // The operator's permission refused a write at its ask: the apply stopped there, and the refusal is why.
            var withheldBy = recheck?.Refusal;
            var error = withheldBy is not null ? WhyWithheld(withheldBy) : stopped?.Error ?? opResult.Message;
            var failure = string.IsNullOrWhiteSpace(error) ? "The Exchange Online changes failed." : Sentence(error);
            // The Exchange Online side did not complete, so the on-premises side is not started: the tag is written last,
            // and never names a configuration that is not there; and the mail tip is a notice about a booking policy
            // that may not be in place.
            const string notStarted = "the Exchange Online changes did not complete";
            // A mail tip that could not be read on-premises was not attempted and was not read: said as that, so a
            // re-run is not expected to write it, and nothing Exchange Online shows of it is told as what the room holds.
            var tipNotRead = tipUnread is null ? null
                : $"The mail tip was not attempted, because {notStarted}, and was not read on-premises: {Sentence(tipUnread)}";
            // A mail tip that is not managed here is said as that, whatever the apply came to.
            var tipNotManagedSaid = tipNotManaged ? MailTipNotManaged(MailTipText(mailTip), exchangeOnlineShows) : null;
            var onPremises = !synced ? ""
                : writesOnPremMailTip ? $" Neither the mail tip nor the room type was written on-premises, because {notStarted}."
                : $" The room type was not written on-premises, because {notStarted}."
                    + (tipNotRead is null ? "" : $" {tipNotRead}") + (tipNotManagedSaid is null ? "" : $" {tipNotManagedSaid}");
            if (synced)
            {
                result.OnPremRoomType = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, notStarted, null);
                if (writesOnPremMailTip)
                    result.OnPremMailTip = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, notStarted, null);
                else if (tipNotRead is not null)
                    result.OnPremMailTip = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotRead, Sent: false, tipNotRead, null);
                else if (tipNotManagedSaid is not null)
                    result.OnPremMailTip = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotManaged, Sent: false, tipNotManagedSaid, null);
            }

            var stoppedAt = stopped?.At ?? sent.UnderWay ?? "a step that writes nothing";
            _logger.LogWarning("Room Type apply for {Room} stopped at {Step}: {Error} (outcome not known: {Unknown})", roomEmail, stoppedAt, error,
                sent.Unknown.Count > 0 ? WriteLedger.Listed(sent.Unknown) : "nothing");

            // Refused at the first write's ask, no write command having been sent: the refusal it is.
            if (withheldBy is not null && !sent.AnyIssued)
            {
                result.RecheckRefusal = withheldBy;
                result.Message = withheldBy.Message;
                return result;
            }
            // A command was sent before the refusal, whatever it came to: the apply is recorded and told as one that
            // sent it, never as a refusal that sent nothing.
            result.WriteSent = sent.AnyIssued;
            result.Tally = sent.Tally(stoppedAtUnknown: withheldBy is null && stopped?.Unanswered == true);
            sent.CarryAlreadyInPlace(result);
            if (synced)
            {
                if (writesOnPremMailTip)
                    result.Tally.NotAttempted.Add(MailTipOnPremises);
                result.Tally.NotAttempted.Add(RoomTypeOnPremises);
            }
            // Whatever it stopped at - a refusal of its very first write included - the result says what was written
            // before the stop, what was sent with its outcome not known, what was not written and what was not attempted.
            // Partial for what is known written; filed Undetermined, never Failed, when an outcome is not known.
            result.Partial = sent.AnyInPlaceBySending;
            result.Undetermined = sent.Unknown.Count > 0;
            result.RecheckRefusal = withheldBy;
            // What Exchange Online refused is not written; what was never sent - the write the operator's permission
            // refused at its ask, the rest of the write the apply stopped in, and every write after it - was not attempted.
            var notAttempted = sent.NotAttempted.Count > 0 ? $" Not attempted: {WriteLedger.Listed(sent.NotAttempted)}." : "";
            var notWritten = (sent.Refused.Count > 0 ? $" Not written: {WriteLedger.Listed(sent.Refused)}." : "") + notAttempted;
            // A stop at a write whose outcome is not known is marked as that, not as a failure; it names what it left unsent.
            var stopError = notAttempted.Length == 0 ? error : error + notAttempted;
            result.Steps.Add(new RoomOperationStep { Stage = $"Stopped at {stoppedAt}", Success = false, NotConfirmed = stopped?.Unanswered == true, Error = stopError });
            result.Message = $"{(result.Partial ? "Partial: the" : "The")} Exchange Online changes stopped at {stoppedAt}: {failure}"
                + (sent.Written.Count > 0 ? $" Written before that: {WriteLedger.Listed(sent.Written)}." : "")
                + (sent.InPlaceAfterLostReplySaid is { } inPlaceAfterLost ? $" {inPlaceAfterLost}" : "")
                + (sent.AlreadyInPlaceSaid is { } inPlaceAlready ? $" {inPlaceAlready}" : "")
                + (sent.Unknown.Count > 0 ? $" Outcome not known: {WriteLedger.Listed(sent.Unknown)}." : "")
                + notWritten
                + (tipNote is null ? "" : $" {tipNote}")
                + onPremises
                + (result.Undetermined ? " Check the room in Exchange Online before re-running." : withheldBy is not null ? "" : " Re-run after fixing the cause.");
            return result;
        }

        var typeName = $"{roomType}" + (site != "none" ? $" ({site})" : "");
        var failedSteps = result.Steps.Where(s => !s.Success).ToList();
        // One rule for the whole apply: failed only when nothing was written, partial when something was written and
        // something was not, and the message names both. Here the booking policy, at the least, was written, so a step
        // that failed makes the apply partial - whichever side the step was on.
        var exchangeOnline = failedSteps.Count > 0
            ? $"Partially configured as {typeName}. {failedSteps.Count} step(s) failed: {string.Join("; ", failedSteps.Select(s => s.Stage))}. "
                + $"Written in Exchange Online: {WriteLedger.Listed(sent.Written)}."
                + (sent.InPlaceAfterLostReplySaid is { } afterLost ? $" {afterLost}" : "")
            : null;

        result.Tally = sent.Tally(stoppedAtUnknown: false);
        sent.CarryAlreadyInPlace(result);

        if (!synced)
        {
            result.Success = exchangeOnline is null;
            result.Partial = exchangeOnline is not null;
            result.Message = string.Join(" ", new[] { exchangeOnline ?? $"Configured as {typeName}.", sent.AlreadyInPlaceSaid, tipNote }.OfType<string>());
            return result;
        }

        // Step 9: the mail tip of a synced room, through on-premises Exchange - on the one recipient the pre-check found
        // under the room's validated AD object, with the cmdlet that fits what that recipient is - and read back there.
        // It is written whenever the Exchange Online steps ran to their end, whether or not one of them failed: it is a
        // notice to senders about the booking policy, which is in place by then, not a label saying the whole
        // configuration is. It is done only when the read-back shows it.
        RoomTypeOnPremOutcome? tip = null;
        string? tipSaid = null;
        if (tipNotManaged)
        {
            // No on-premises Exchange server is set: the mail tip is not managed here, and nothing of it was read or
            // written. A type that has no mail tip leaves nothing undone by that - the step is done, and says that a tip
            // left from an earlier type is to be cleared by hand; a type that has one could not have it set, and the
            // step fails. Either way the copy Exchange Online shows is quoted, as a copy.
            var typeTip = MailTipText(mailTip);
            var notManaged = MailTipNotManaged(typeTip, exchangeOnlineShows);
            tip = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotManaged, Sent: false, notManaged, null);
            result.OnPremMailTip = tip;
            result.Steps.Add(new RoomOperationStep { Stage = MailTipOnPremUnusableStage, Success = typeTip is null, Error = notManaged });
            tipSaid = notManaged;
        }
        else if (tipUnread is not null)
        {
            // The room's mail tip on-premises is not known, so the mail tip was not checked: nothing of it was written
            // there, and whether a mail tip was to be set, replaced or cleared is not known. Never a success and never
            // "nothing to do", whatever the copy of the mail tip Exchange Online shows: that copy is quoted, as a copy
            // that can be behind, and decides nothing. One sentence, whatever the cause, which it names; and what to do.
            var notChecked = string.Join(" ", new[]
            {
                $"The mail tip was not checked - it could not be read on-premises: {Sentence(tipUnread)}",
                ExchangeOnlineCopyBehind(exchangeOnlineShows),
                "Re-apply once on-premises Exchange answers for the room.",
            }.OfType<string>());
            tip = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotRead, Sent: false, notChecked, null);
            result.OnPremMailTip = tip;
            result.Steps.Add(new RoomOperationStep { Stage = MailTipOnPremUnusableStage, Success = false, Error = notChecked });
            tipSaid = notChecked;
        }
        else if (writesOnPremMailTip)
        {
            var cmdlet = onPremRecipient!.WriteCmdlet;
            _operationTrace?.Step("SetMailTipOnPrem", backend: "OnPremExchange", command: cmdlet, target: onPremRecipient.ObjectGuid);
            var tipWrite = await WriteOnPremMailTipAsync(roomEmail, onPremRecipient, mailTip, directory, recheck);
            tip = tipWrite.Withheld is not null
                ? new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, tipWrite.Error, null)
                : RoomTypeOnPremOutcome.Of(tipWrite.Error, tipWrite.Written, tipWrite.Confirmed, tipWrite.Sent, tipWrite.Unknown, onPremRecipient.ObjectGuid);
            result.OnPremMailTip = tip;
            result.MailTipWrittenDirectoryObject = tipWrite.Written;
            result.MailTipOutcome = tip.State switch
            {
                RoomTypeOnPremState.Written or RoomTypeOnPremState.ConfirmedInPlace => RoomMailTipOutcome.Made,
                RoomTypeOnPremState.Unknown => RoomMailTipOutcome.NotKnown,
                _ => RoomMailTipOutcome.NotMade,
            };
            result.Steps.Add(new RoomOperationStep
            {
                Stage = MailTipOnPremStage(cmdlet),
                Success = tipWrite.Error is null,
                NotConfirmed = tip.State == RoomTypeOnPremState.Unknown,
                Error = tipWrite.Error ?? tipWrite.Confirmed,
            });
            var clearing = mailTip is null;
            // The text this write takes away, when the room held one the type's is not: named with what became of it.
            var previous = tipPlan is { Changes: true } ? SaidTip(tipPlan.Previous) : null;
            tipSaid = tip.State switch
            {
                RoomTypeOnPremState.Written => clearing
                    ? $"The room's mail tip {previous}, one a room type sets, was cleared on-premises ({cmdlet}), read back as cleared, and will clear in Exchange Online after the organization's next directory synchronization, where there is one."
                    : previous is not null
                        ? $"The room's mail tip {previous} was replaced on-premises ({cmdlet}) with {SaidTip(tipPlan!.New)}, read back, and will show in Exchange Online after the organization's next directory synchronization, where there is one."
                        : $"The mail tip was written on-premises ({cmdlet}), read back, and will show in Exchange Online after the organization's next directory synchronization, where there is one.",
                RoomTypeOnPremState.ConfirmedInPlace => (clearing
                    ? $"The room's mail tip read back as cleared on-premises after {cmdlet} reported an error."
                    : $"The mail tip read back as set on-premises after {cmdlet} reported an error.")
                    + (previous is not null ? $" Before this apply the room held {previous}." : ""),
                RoomTypeOnPremState.Unknown =>
                    $"Whether the mail tip was {(clearing ? "cleared" : "written")} on-premises is not known: {Sentence(tip.Reason ?? "the write's outcome could not be read")} Check the room's mail tip on-premises before re-running.",
                RoomTypeOnPremState.NotAttempted => $"The mail tip was not {(clearing ? "cleared" : "written")} on-premises: {tip.Reason}",
                _ => $"The mail tip was NOT {(clearing ? "cleared" : "written")} on-premises: {Sentence(tip.Reason ?? "the write failed")}",
            };
        }
        else if (tipPlan is { Action: RoomMailTipAction.Leave })
        {
            // A mail tip no room type sets: nothing is sent, and the result quotes what was left.
            tipSaid = $"The room's mail tip {SaidTip(tipPlan.Previous)} was left in place on-premises: {MailTipNotRecognised}.";
        }

        // Step 10: the room type tag of a synced room, on the room's AD account - the object the room binder bound, by
        // its objectGUID, through the server the preflight proved - and read back from there. The tag says the room is
        // configured as its type, so it is written last and only once that configuration is in place: a failed removal
        // of existing permissions, or a calendar permission that was not set, leaves the tag unwritten and the apply to
        // be re-run. The mail tip does not hold it back: it is a notice to senders, no part of who may book the room.
        // It is done only when the read-back shows it.
        RoomTypeOnPremOutcome tag;
        string tagSaid;
        if (failedSteps.Count > 0)
        {
            const string withheld = "an Exchange Online step failed";
            tag = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, withheld, null);
            tagSaid = $"The room type was not written on-premises, because {withheld}: the tag is written only once the configuration it names is in place.";
        }
        else if (recheck?.Refusal is { } refusedAtTheTip)
        {
            // The operator's permission refused the mail tip at its ask: the tag after it is not attempted either.
            var notSent = WithheldBecause(refusedAtTheTip);
            tag = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, notSent, null);
            tagSaid = $"The room type was not written on-premises: {notSent}";
        }
        else
        {
            _operationTrace?.Step("SetRoomTypeOnPrem", backend: "AD", command: "Set-ADUser", target: room.DirectoryObjectGuid ?? roomEmail);
            var write = await WriteDirectoryAttributesAsync(room, roomEmail,
                new Dictionary<string, object>(StringComparer.Ordinal) { [RoomTypeAttribute] = customAttr9 }, RoomTypeReadBack, RoomTypeWords,
                $"Set-ADUser room type for {roomEmail}", RoomTypeNoDirectoryObject(roomEmail), adServer, directory, recheck);
            tag = write.Withheld is not null
                ? new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotAttempted, Sent: false, write.Error, null)
                : RoomTypeOnPremOutcome.Of(write.Error, write.Written, write.Confirmed, write.Sent, write.Unknown, room.DirectoryObjectGuid);
            result.WrittenDirectoryObject = write.Written;
            result.DirectoryAttributesConfirmed = write.Confirmed;
            result.Steps.Add(new RoomOperationStep { Stage = RoomTypeOnPremStage, Success = write.Error is null, Error = write.Error ?? write.Confirmed });
            tagSaid = tag.State switch
            {
                RoomTypeOnPremState.Written =>
                    $"The room type was written on-premises, read back from {DirectoryServerSaid(adServer)}, and will show in Exchange Online after the organization's next directory synchronization, where there is one.",
                RoomTypeOnPremState.ConfirmedInPlace =>
                    $"The room type read back from {DirectoryServerSaid(adServer)} as set on-premises after Set-ADUser reported an error, and will show in Exchange Online after the organization's next directory synchronization, where there is one.",
                RoomTypeOnPremState.Unknown =>
                    $"Whether the room type was written on-premises is not known: {Sentence(tag.Reason ?? "the write's outcome could not be read")} Check the room's {RoomTypeAttribute} on-premises before re-running.",
                RoomTypeOnPremState.NotAttempted => $"The room type was not written on-premises: {tag.Reason}",
                _ => $"The room type was NOT written on-premises: {Sentence(tag.Reason ?? "the write failed")}",
            };
        }
        result.OnPremRoomType = tag;

        // One rule for the whole apply, on both sides: a success only when every step and both on-premises writes are
        // in place; otherwise partial - the booking policy, at the least, was written - and Undetermined when an
        // on-premises write was sent and its outcome is not known. The message names each.
        static bool InPlace(RoomTypeOnPremOutcome side) => side.State is RoomTypeOnPremState.Written or RoomTypeOnPremState.ConfirmedInPlace;
        // A mail tip that is not managed here leaves nothing undone for a type that has none to set.
        var tipHolds = tip is null || InPlace(tip) || (tip.State == RoomTypeOnPremState.NotManaged && MailTipText(mailTip) is null);
        var onPremisesInPlace = tipHolds && InPlace(tag);
        if (tip is not null && !(tip.State == RoomTypeOnPremState.NotManaged && MailTipText(mailTip) is null))
            result.Tally.Add(MailTipOnPremises, tip);
        result.Tally.Add(RoomTypeOnPremises, tag);
        result.Success = exchangeOnline is null && onPremisesInPlace;
        result.Partial = !result.Success;
        result.Undetermined = tip?.State == RoomTypeOnPremState.Unknown || tag.State == RoomTypeOnPremState.Unknown;
        var head = exchangeOnline ?? (onPremisesInPlace ? $"Configured as {typeName}." : $"Configured as {typeName} in Exchange Online.");
        // The operator's permission refused an on-premises write at its ask: what was written stands, and is said.
        result.RecheckRefusal = recheck?.Refusal;
        var notWrittenOnPremises = result.RecheckRefusal is null
            && (tip?.State == RoomTypeOnPremState.Failed || tag.State is RoomTypeOnPremState.Failed or RoomTypeOnPremState.NotAttempted);
        result.Message = string.Join(" ", new[] { head, sent.AlreadyInPlaceSaid, tipSaid, tagSaid }.OfType<string>()) + (notWrittenOnPremises ? " Re-run after fixing the cause." : "");
        return result;
    }

    /// <summary>The Active Directory attribute behind Exchange's <c>CustomAttribute9</c>, which holds a room's type tag.</summary>
    internal const string RoomTypeAttribute = "extensionAttribute9";

    private static readonly string[] RoomTypeReadBack = [RoomTypeAttribute];

    /// <summary>The step a synced room's on-premises room type write is shown as.</summary>
    internal const string RoomTypeOnPremStage = "Room type on-premises (Set-ADUser)";

    /// <summary>The step the room type tag and mail tip of a room that is not synced, sent to Exchange Online together, are shown as.</summary>
    internal const string TagAndMailTipStage = "Set-Mailbox (CustomAttribute9/MailTip)";

    /// <summary>The step the room type tag of a room that is not synced, sent to Exchange Online by itself for a type with no mail tip, is shown as.</summary>
    internal const string TagStage = "Set-Mailbox (CustomAttribute9)";

    /// <summary>The step the clearing of the mail tip of a room that is not synced, sent to Exchange Online by itself after the tag, is shown as.</summary>
    internal const string MailTipStage = "Set-Mailbox (MailTip)";

    /// <summary>The step a synced room's mail tip, written through on-premises Exchange with <paramref name="cmdlet"/>, is shown as.</summary>
    internal static string MailTipOnPremStage(string cmdlet) => $"Mail tip on-premises ({cmdlet})";

    /// <summary>
    /// The step a synced room's mail tip is shown as when nothing was sent for it on-premises: failed when it could not
    /// be read there, and so was not checked, or is not managed here and the type has a mail tip that could not be set;
    /// done, with a note, when it is not managed here and the type has none.
    /// </summary>
    internal const string MailTipOnPremUnusableStage = "Mail tip on-premises";

    // What a Room Type apply writes in Exchange Online, as its result names each: the words a result that is not a clean
    // success uses to say what was written and what was not.
    private const string ExistingPermissionsRemoval = "the removal of the existing calendar permissions";
    private const string BookingPolicy = "the booking policy";
    private const string MailTipClearing = "the clearing of the mail tip";
    private const string CalendarPermissions = "the calendar permissions";
    private const string TimeZoneWrite = "the time zone";
    private const string WorkingHoursWrite = "the working hours";
    private const string MailTipInExchangeOnline = "the mail tip";
    private const string MailTipOnPremises = "the mail tip on-premises";
    private const string RoomTypeOnPremises = "the room type on-premises";

    /// <summary>
    /// How a result opens the list of what Exchange Online answered is already in place - apart from what this apply
    /// wrote and from what was not written.
    /// </summary>
    internal const string AlreadyInPlaceLead = "Exchange answered that it is already in place:";

    /// <summary>
    /// How a result opens the list of what was sent, got no answer or an error, and was then read back in place - apart
    /// from what this apply's own answer wrote and from what was already in place.
    /// </summary>
    internal const string InPlaceAfterLostReplyLead = "Read back in place after a lost reply or an error, not known to be written by this apply:";

    // The closed list of what an apply can find already in place (RoomOperationResult.AlreadyInPlaceKinds).
    public const string CalendarPermissionInPlace = "CalendarPermission";
    public const string PermissionRemovalInPlace = "PermissionRemoval";
    public const string RoomListMembershipInPlace = "RoomListMembership";

    /// <summary>
    /// What one Room Type apply has sent to Exchange Online: each write planned, in the order it is sent, then settled as
    /// written, not written, sent with its outcome not known, or some of each. A write planned and never settled - every
    /// one after the write the apply stopped at - is not written.
    /// </summary>
    private sealed class WriteLedger
    {
        private readonly List<string> _pending = [];
        private readonly List<string> _refused = [];
        private readonly List<string> _withheld = [];
        private readonly List<string> _skipped = [];

        /// <summary>What Exchange Online took, in the order it was sent.</summary>
        public List<string> Written { get; } = [];

        /// <summary>What was sent and not answered: whether Exchange Online wrote it is not known.</summary>
        public List<string> Unknown { get; } = [];

        /// <summary>What was sent and refused.</summary>
        public IReadOnlyList<string> Refused => _refused;

        /// <summary>
        /// What was not attempted: the write the operator's permission refused at its ask, the rest of a write the apply
        /// stopped in, then what was never settled.
        /// </summary>
        public IReadOnlyList<string> NotAttempted => [.. _withheld, .. _skipped, .. _pending];

        /// <summary>
        /// What is in place without this apply having written it: an entry that was to be added and that Exchange
        /// Online answered is there, one that was to be removed and that it answered is gone - each as the read after
        /// that answer showed it, with Exchange Online's own words. Neither written by this apply nor left unwritten.
        /// </summary>
        public List<string> AlreadyInPlace { get; } = [];

        /// <summary>The kinds of what is already in place, from the closed list an audit row records.</summary>
        public List<string> AlreadyInPlaceKinds { get; } = [];

        /// <summary>What is already in place, as a result says it; null when nothing is.</summary>
        public string? AlreadyInPlaceSaid => AlreadyInPlace.Count == 0 ? null : $"{AlreadyInPlaceLead} {Listed(AlreadyInPlace)}.";

        /// <summary>
        /// What was sent, got no answer or an error that does not say it was already so, and was then read back in place:
        /// in place, and who made it so is not known. Neither written by this apply's own answer nor already in place.
        /// </summary>
        public List<string> InPlaceAfterLostReply { get; } = [];

        /// <summary>What was read back in place after a lost reply, as a result says it; null when nothing was.</summary>
        public string? InPlaceAfterLostReplySaid => InPlaceAfterLostReply.Count == 0 ? null : $"{InPlaceAfterLostReplyLead} {Listed(InPlaceAfterLostReply)}.";

        /// <summary>Whether anything is in place by this apply's sending: written by its own answer, or read back after a lost reply.</summary>
        public bool AnyInPlaceBySending => Written.Count > 0 || InPlaceAfterLostReply.Count > 0;

        /// <summary>The write under way, when one is.</summary>
        public string? UnderWay { get; private set; }

        /// <summary>
        /// Whether any write command was handed to Exchange Online, whatever it came to - taken, refused, answered as
        /// already in place, or not answered. False only for an apply that sent none.
        /// </summary>
        public bool AnyIssued { get; private set; }

        public void Issued() => AnyIssued = true;

        public void Plan(string what) => _pending.Add(what);

        public void Begin(string what) => UnderWay = what;

        public void Settle(string what, string? written, string? notWritten, string? unknown = null, IEnumerable<string>? alreadyInPlace = null,
            string? withheld = null, string? notAttempted = null, IEnumerable<string>? afterLostReply = null)
        {
            _pending.Remove(what);
            if (afterLostReply is not null)
                InPlaceAfterLostReply.AddRange(afterLostReply);
            if (notAttempted is not null)
                _skipped.Add(notAttempted);
            if (written is not null)
                Written.Add(written);
            if (notWritten is not null)
                _refused.Add(notWritten);
            if (unknown is not null)
                Unknown.Add(unknown);
            if (withheld is not null)
                _withheld.Add(withheld);
            if (alreadyInPlace is not null)
            {
                var before = AlreadyInPlace.Count;
                AlreadyInPlace.AddRange(alreadyInPlace);
                var kind = what == ExistingPermissionsRemoval ? PermissionRemovalInPlace : CalendarPermissionInPlace;
                if (AlreadyInPlace.Count > before && !AlreadyInPlaceKinds.Contains(kind))
                    AlreadyInPlaceKinds.Add(kind);
            }
            UnderWay = null;
        }

        /// <summary>One write, settled whole by the answer it got.</summary>
        public void Settle(string what, WriteAnswer answer) => Settle(what,
            answer == WriteAnswer.Taken ? what : null,
            answer == WriteAnswer.Refused ? what : null,
            answer == WriteAnswer.Unanswered ? what : null,
            withheld: answer == WriteAnswer.Withheld ? what : null);

        public void Wrote(string what) => Settle(what, what, null);

        /// <summary>Something the apply set out to do and sends nothing for: not attempted, recorded when that is known.</summary>
        public void NotSent(string what) => _skipped.Add(what);

        /// <summary>What is already in place, as the result says it and by kind, onto <paramref name="result"/>.</summary>
        public void CarryAlreadyInPlace(RoomOperationResult result)
        {
            result.AlreadyInPlace = AlreadyInPlaceSaid;
            result.AlreadyInPlaceKinds.AddRange(AlreadyInPlaceKinds);
        }

        /// <summary>What the apply sent to Exchange Online came to, each kind of outcome apart.</summary>
        public RoomWriteTally Tally(bool stoppedAtUnknown)
        {
            var tally = new RoomWriteTally { StoppedAtUnknown = stoppedAtUnknown };
            tally.Written.AddRange(Written);
            tally.AlreadyInPlace.AddRange(AlreadyInPlace);
            tally.InPlaceAfterLostReply.AddRange(InPlaceAfterLostReply);
            tally.NotConfirmed.AddRange(Unknown);
            tally.FailedOrRefused.AddRange(_refused);
            tally.NotAttempted.AddRange(NotAttempted);
            return tally;
        }

        public static string Listed(IEnumerable<string> what) => string.Join(", ", what);
    }

    /// <summary>What became of one write a Room Type apply sent to Exchange Online.</summary>
    private enum WriteAnswer
    {
        /// <summary>Exchange Online took it.</summary>
        Taken,

        /// <summary>Exchange Online answered that it would not, or the pre-flight error proves no cmdlet ran: nothing was written by it.</summary>
        Refused,

        /// <summary>
        /// It was sent and its failure is not Exchange Online's answer - no answer came back, or nothing in the failure
        /// says which: whether it was written is not known.
        /// </summary>
        Unanswered,

        /// <summary>The operator's permission, asked immediately before it, refused it: it was not sent.</summary>
        Withheld,
    }

    /// <summary>
    /// One write's answer: what it was, the failure's own words when it was not taken, and any further error records.
    /// </summary>
    /// <param name="Named">
    /// True when the failure is the one answer the sender asked <see cref="SendWrite"/> to recognise: a refusal of a kind
    /// the sender follows with another command.
    /// </param>
    /// <param name="Because">
    /// For a write whose outcome is not known, what its failure shows of why, in the words every Exchange write uses
    /// (<see cref="ExchangeServiceBase.UnknownOutcomeCause"/>): no answer came back, or an error did that does not show
    /// whether the command took effect.
    /// </param>
    private readonly record struct SentWrite(WriteAnswer Answer, string? Error, string? Detail, bool Named = false, string? Because = null)
    {
        /// <summary>Everything the failure said, as a step shows it.</summary>
        public string Said => Detail is null ? Error ?? "" : $"{Error} | {Detail}";

        /// <summary>Why the outcome of a write that was sent is not known, as a step says it: the cause, then the failure's own words.</summary>
        public string NotKnownBecause => $"{Because ?? ErrorShowsNoOutcome} ({Said.Trim().TrimEnd('.')}).";

        /// <summary>
        /// What an apply that stops at this write says it stopped on: why the write's outcome is not known, with the
        /// failure's words, for a write that was not answered; a refusal's own words otherwise.
        /// </summary>
        public string StoppedOn => Answer == WriteAnswer.Unanswered ? NotKnownBecause : Error ?? "";
    }

    /// <summary>What an Exchange Online write's answer makes of the mail tip change it carried.</summary>
    private static RoomMailTipOutcome MailTipOutcomeOf(WriteAnswer answer) => answer switch
    {
        WriteAnswer.Taken => RoomMailTipOutcome.Made,
        WriteAnswer.Refused or WriteAnswer.Withheld => RoomMailTipOutcome.NotMade,
        _ => RoomMailTipOutcome.NotKnown,
    };

    /// <summary>
    /// Sends the one write queued on <paramref name="ps"/> and says what became of it. It is invoked on a tracker of its
    /// own, so its failure is read as this write's, and what that tracker classified is carried to the apply's, which the
    /// pool reads to discard the connection.
    /// </summary>
    /// <remarks>
    /// What a failure shows of the write's answer is the base's to read, by the one rule every Exchange write is read by
    /// (<see cref="ExchangeServiceBase.OutcomeUnknown"/>): refused when Exchange Online answered with an error, or when
    /// the pre-flight error proves no cmdlet ran - nothing was written by it; otherwise sent, with whether it was
    /// written not known. Nothing here reads the failure's words.
    /// </remarks>
    /// <param name="named">
    /// A refusal the sender follows with another command, recognised by a shared piece of the app and given the failure
    /// and the tracker its invoke classified on. A failure it recognises is Exchange Online's answer - refused, and
    /// <see cref="SentWrite.Named"/> - whatever else the failure shows. Null for a write that has none.
    /// </param>
    private static SentWrite SendWrite(PowerShell ps, ConnectionErrorTracker apply, Func<Exception, ConnectionErrorTracker, bool>? named = null,
        CommandRecheck? recheck = null, WriteLedger? ledger = null)
    {
        // The operator's permission, asked on this thread with the write built, immediately before it is sent: refused,
        // the write is not sent.
        if (RefusalAtTheCommand(recheck) is not null)
        {
            ps.Commands.Clear();
            return new SentWrite(WriteAnswer.Withheld, WithheldBecause(recheck!.Refusal!), null);
        }

        // Issued from here, whatever it comes to.
        ledger?.Issued();

        var own = new ConnectionErrorTracker();
        try
        {
            Invoke(ps, own);
            return new SentWrite(WriteAnswer.Taken, null, null);
        }
        catch (Exception ex)
        {
            var (primary, detail) = ResolveFailure(ex);
            if (named?.Invoke(ex, own) == true)
                return new SentWrite(WriteAnswer.Refused, primary, detail, Named: true);
            return NotAnswered(ex, own) ?? new SentWrite(WriteAnswer.Refused, primary, detail);
        }
        finally
        {
            CalendarPermissionService.Carry(own, apply);
        }
    }

    /// <summary>
    /// A sent write's failure read by the one rule <see cref="SendWrite"/> reads it by (<see cref="ExchangeServiceBase.OutcomeUnknown"/>):
    /// the write, sent and not answered - whether it was written not known, and why, in the words every Exchange write
    /// uses - or null when the failure is Exchange Online's answer that it would not, or the pre-flight error.
    /// </summary>
    /// <param name="tracker">The tracker the failed write was invoked on.</param>
    private static SentWrite? NotAnswered(Exception ex, ConnectionErrorTracker tracker)
    {
        if (!OutcomeUnknown(ex, tracker))
            return null;
        var (primary, detail) = ResolveFailure(ex);
        return new SentWrite(WriteAnswer.Unanswered, primary, detail, Because: UnknownOutcomeCause(ex, tracker));
    }

    /// <summary>The step a room whose sync state was not read is refused at (<see cref="RoomOperationResult.RefusedBeforeWrite"/>).</summary>
    public const string SyncStateRefusalStep = "SyncState";

    /// <summary>The step a synced room is refused at when its on-premises write cannot be proven beforehand.</summary>
    public const string OnPremPreflightRefusalStep = "OnPremPreflight";

    // -------------------------------------------------------------------------
    // The mail tip of a synced room, through on-premises Exchange
    // -------------------------------------------------------------------------
    // Exchange Online refuses the mail tip of a mailbox synchronized from on-premises: the directory is its master. It is
    // written there through Exchange - Set-RemoteMailbox -MailTip, the supported route (owner ruling 2026-11-16,
    // .agents/decisions.md) - in a session opened with the module's one credential, the account that also writes the
    // room's AD attributes, through the shared session pieces every on-premises module uses (OpenOnPremRunspace,
    // ConnectOnPrem, the server's two-at-a-time throttle). The recipient is bound by the objectGUID of the AD account the
    // room binder bound, never by the typed string: a cloud room's account is a remote mailbox on-premises, which
    // Get-Mailbox does not return - the binding the Send As half of Mailbox Permissions makes through Get-User.

    /// <summary>
    /// What on-premises Exchange holds a synced room as, under the room's validated AD object, and its mail tip there
    /// as the pre-check read it. <see cref="Remote"/>: a remote mailbox - the room's mailbox is in Exchange Online -
    /// read and written with the RemoteMailbox cmdlets; otherwise a mailbox that lives on-premises, with the Mailbox
    /// ones. <see cref="MailTipReported"/> is false when the read carried no mail tip property at all.
    /// <see cref="DomainController"/> is the controller on-premises Exchange was asked through for that read, and is
    /// asked through for the write and its read-back: the one located for the domain the room's account lives in, where
    /// the tag is written; null only when that account's distinguished name names no domain to locate one in.
    /// </summary>
    private sealed record OnPremRecipient(string ObjectGuid, bool Remote, string? MailTip, bool MailTipReported, string? DomainController)
    {
        public string ReadCmdlet => Remote ? "Get-RemoteMailbox" : "Get-Mailbox";

        public string WriteCmdlet => Remote ? "Set-RemoteMailbox" : "Set-Mailbox";
    }

    /// <summary>Test seam: the wait between two read-backs of the mail tip. Production sleeps.</summary>
    internal Action<TimeSpan> MailTipReadBackPause { get; set; } = Thread.Sleep;

    // One pipeline, parameters only: the on-premises endpoint runs one command per call and no script. A null mail tip
    // clears the one the recipient holds. Pinned, the command names the domain controller on-premises Exchange is to
    // read and write through - the one located for the domain the room's account lives in. The read that binds the
    // recipient, the write and its read-back all name it: an account in another domain of the forest is asked for in
    // its own domain, not in whichever one the session's recipient scope covers, and a read is never answered by a
    // controller the write has not reached.
    internal static string OnPremMailTipWriteScript(string cmdlet, bool pinned = true) => pinned
        ? $"param($Identity, $MailTip, $DomainController) {cmdlet} -Identity $Identity -MailTip $MailTip -DomainController $DomainController -ErrorAction Stop"
        : $"param($Identity, $MailTip) {cmdlet} -Identity $Identity -MailTip $MailTip -ErrorAction Stop";

    internal static string OnPremRecipientReadScript(string cmdlet, bool pinned = true) => pinned
        ? $"param($Identity, $DomainController) {cmdlet} -Identity $Identity -DomainController $DomainController -ErrorAction Stop"
        : $"param($Identity) {cmdlet} -Identity $Identity -ErrorAction Stop";

    // One read of the room's on-premises recipient, by the objectGUID it is bound by, through the domain controller
    // given - or in the session's own scope when there is none to name.
    private static void AddOnPremRecipientRead(PowerShell ps, object? session, string cmdlet, string objectGuid, string? domainController) =>
        AddOnPremRead(ps, session, OnPremRecipientReadScript(cmdlet, domainController is not null),
            domainController is null ? [objectGuid] : [objectGuid, domainController]);

    /// <summary>
    /// What a synced room's mail tip needs of on-premises Exchange, found out before the first Exchange Online write and
    /// without writing: the server setting - missing, or not an address - a session opened with the module's credential,
    /// and exactly one on-premises Exchange recipient under the room's validated AD object, with its mail tip there.
    /// Returns the recipient, or why on-premises Exchange cannot be used for the mail tip. That reason refuses nothing:
    /// the mail tip is one part of the apply, and the rest of it goes on without it.
    /// </summary>
    private async Task<(OnPremRecipient? recipient, string? problem)> PreflightOnPremMailTipAsync(ValidatedMailbox room, string roomEmail, string? domainController, ConferenceRoomDirectorySession directory)
    {
        (OnPremRecipient? recipient, string? problem) Unusable(string problem, Exception? failure = null)
        {
            _logger.LogWarning(failure, "On-premises mail tip pre-check for {Room}: on-premises Exchange cannot be used for the mail tip, and the rest of the apply goes on: {Problem}", roomEmail, problem);
            return (null, problem);
        }

        if (string.IsNullOrWhiteSpace(_onPremServerUri))
            return Unusable($"{OnPremNotConfigured}.");
        if (!Uri.TryCreate(_onPremServerUri.Trim(), UriKind.Absolute, out var server) || (server.Scheme != Uri.UriSchemeHttp && server.Scheme != Uri.UriSchemeHttps))
            return Unusable($"the server setting cannot be read as an address: OnPremExchange:ServerUri is '{_onPremServerUri}', which is not an http or https URI.");

        if (room.DirectoryObjectGuid is not { } objectGuid)
            return Unusable("the room's recipient there is found by its validated Active Directory object, and none was validated for the room.");

        // The row's one lookup, answered by the AD pre-check before this one, which refused the row had it returned none.
        var lookup = await directory.LookupAsync(() => LookupDirectoryCredentialAsync($"on-premises Exchange mail tip pre-check for {roomEmail}", CancellationToken.None));
        if (lookup.Credentials is not { } creds)
            return Unusable($"{DirectoryCredentialRefusal(lookup)}.");

        try
        {
            return await ThrottledAsync(() => Task.Run(() =>
            {
                using var runspace = OpenOnPremRunspace(CancellationToken.None);
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;
                try
                {
                    try
                    {
                        ConnectOnPrem(ps, creds.username, creds.password, creds.domain);
                    }
                    catch (Exception ex)
                    {
                        return Unusable($"its session could not be opened with the module's credential: {Sentence(ResolveFailure(ex).primary)}", ex);
                    }

                    var (recipient, problem, failure) = ReadOnPremRecipient(ps, ps.Runspace.SessionStateProxy.GetVariable("onpremSession"), objectGuid, domainController);
                    return recipient is not null ? (recipient, (string?)null) : Unusable(problem!, failure);
                }
                finally
                {
                    RemoveOnPremSession(ps);
                }
            }), _onPremThrottle);
        }
        catch (Exception ex)
        {
            // The wait for the on-premises server, or the session's runspace: nothing was asked.
            return Unusable($"on-premises Exchange could not be asked: {Sentence(ResolveFailure(ex).primary)}", ex);
        }
    }

    // The one recipient on-premises Exchange holds under the room's validated AD object, and what it is: asked as a
    // remote mailbox first - what a room whose mailbox is in Exchange Online is on-premises - and then as a mailbox, for
    // a room whose mailbox lives on-premises. Exchange's own not-found is the one failure that is an answer
    // (ReadUnlessNotFound); any other is the read's failure, told as the cmdlet's - or as the account's missing right to
    // run it. More than one answer, or another recipient's, binds nothing. Returns the recipient, or why there is none
    // to read or write - a clause that follows "it could not be read on-premises:" - and the failure behind it.
    private static (OnPremRecipient? recipient, string? problem, Exception? failure) ReadOnPremRecipient(PowerShell ps, object? session, string objectGuid, string? domainController)
    {
        if (session is null)
            return (null, "no on-premises Exchange session was opened to read the room's recipient in.", null);

        foreach (var remote in new[] { true, false })
        {
            var cmdlet = remote ? "Get-RemoteMailbox" : "Get-Mailbox";
            System.Collections.ObjectModel.Collection<PSObject> rows;
            try
            {
                AddOnPremRecipientRead(ps, session, cmdlet, objectGuid, domainController);
                rows = ReadUnlessNotFound(ps, new ConnectionErrorTracker());
            }
            catch (Exception ex)
            {
                return (null, $"the room's recipient there could not be read: {OnPremCommandFailed(cmdlet, ex)}", ex);
            }

            if (rows.Count == 0)
                continue;
            if (rows.Count > 1)
                return (null, $"on-premises Exchange answered {rows.Count} recipients ({cmdlet}) for the Active Directory object {objectGuid}, so the mail tip cannot be bound to one.", null);

            var answered = ReadListGuid(rows[0]);
            if (!string.Equals(answered, objectGuid, StringComparison.OrdinalIgnoreCase))
                return (null, $"on-premises Exchange answered the Active Directory object {objectGuid} with a different recipient ({answered ?? "no GUID"}), so the mail tip cannot be bound to it.", null);

            var mailTip = rows[0].Properties["MailTip"];
            return (new OnPremRecipient(objectGuid, remote, MailTipText(mailTip?.Value?.ToString()), mailTip is not null, domainController), null, null);
        }

        // Not found says what was asked and where, and no more: whether the account is no Exchange recipient
        // on-premises, or on-premises Exchange does not search where it lives, is not known here, so no remedy is named.
        var asked = domainController is null
            ? "in the scope its session searches"
            : $"asked through {domainController}, a domain controller of the domain the room's account lives in";
        return (null, $"on-premises Exchange found no recipient - neither a remote mailbox nor a mailbox - under the Active Directory object {objectGuid}, {asked}. Either the account is not an Exchange recipient on-premises, or on-premises Exchange does not search the domain it lives in.", null);
    }
    /// <summary>
    /// A synced room's mail tip, written on its on-premises recipient - <paramref name="mailTip"/>, or cleared when it is
    /// null - and decided by reading it back there, never by what the write reported. Every outcome of the write is held
    /// for the read-back: written when it shows the value this apply asked for; confirmed in place when the write
    /// reported an error and it shows it all the same; not known when it cannot be made, or does not show the value
    /// after a write that may have taken; and failed - known not made - only when on-premises Exchange refused the
    /// write and the read-back shows what the room held before it.
    /// </summary>
    private async Task<DirectoryWriteResult> WriteOnPremMailTipAsync(string roomEmail, OnPremRecipient recipient, string? mailTip, ConferenceRoomDirectorySession directory,
        CommandRecheck? recheck)
    {
        var cmdlet = recipient.WriteCmdlet;
        var lookup = await directory.LookupAsync(() => LookupDirectoryCredentialAsync($"on-premises Exchange mail tip for {roomEmail}", CancellationToken.None));
        if (lookup.Credentials is not { } creds)
            return DirectoryWriteResult.NotSent($"{DirectoryCredentialRefusal(lookup)}. {cmdlet} was not sent.");

        var asked = MailTipText(mailTip);
        var sent = new System.Runtime.CompilerServices.StrongBox<bool>();
        try
        {
            return await ThrottledAsync(() => Task.Run(() =>
            {
                using var runspace = OpenOnPremRunspace(CancellationToken.None);
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;
                try
                {
                    try
                    {
                        ConnectOnPrem(ps, creds.username, creds.password, creds.domain);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "On-premises mail tip write for {Room}: the session could not be opened; {Cmdlet} was not sent", roomEmail, cmdlet);
                        return DirectoryWriteResult.NotSent($"On-premises Exchange could not be reached, so {cmdlet} was not sent: {Sentence(ResolveFailure(ex).primary)}");
                    }

                    var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                    if (session is null)
                        return DirectoryWriteResult.NotSent($"No on-premises Exchange session was opened, so {cmdlet} was not sent.");

                    // The write, bound to the recipient's objectGUID: a session that breaks once it is sent is read as
                    // such by the read-back that follows on it.
                    var pinned = recipient.DomainController is not null;
                    AddOnPremWrite(ps, session, OnPremMailTipWriteScript(cmdlet, pinned),
                        pinned ? [recipient.ObjectGuid, mailTip!, recipient.DomainController!] : [recipient.ObjectGuid, mailTip!]);

                    // The operator's permission, asked again on this thread once the write is built, immediately before it
                    // is sent - after the credential, the throttle slot and the session: refused, nothing is sent.
                    if (RefusalAtTheCommand(recheck) is not null)
                    {
                        ps.Commands.Clear();
                        return DirectoryWriteResult.WithheldBy(recheck!.Refusal!);
                    }

                    Exception? writeError = null;
                    var refused = false;
                    sent.Value = true;
                    var write = new ConnectionErrorTracker();
                    try
                    {
                        Invoke(ps, write);
                    }
                    catch (Exception ex)
                    {
                        writeError = ex;
                        // On-premises Exchange's own answer - a refusal, by the rule every Exchange write is read by.
                        refused = !OutcomeUnknown(ex, write);
                        ps.Commands.Clear();
                        ps.Streams.Error.Clear();
                    }

                    // Done is the mail tip reading back as asked, on the recipient written, through the controller
                    // written through. A write that may have taken - one on-premises Exchange accepted, or one whose
                    // failure is not its answer - is read until it shows, a few times with a pause, since a read made
                    // the moment after a write can be answered before the write shows; one it refused is read once.
                    string? shown = null;
                    string? readError = null;
                    var shows = false;
                    try
                    {
                        bool Shows()
                        {
                            shown = ReadOnPremMailTip(ps, session, recipient);
                            return string.Equals(shown, asked, StringComparison.Ordinal);
                        }
                        shows = refused ? Shows() : MailboxPermissionService.ReadBackShows(true, Shows, MailTipReadBackPause);
                    }
                    catch (Exception ex)
                    {
                        readError = Sentence(ResolveFailure(ex).primary);
                    }

                    // A read-back that does not show the mail tip asked for proves nothing about a write that may
                    // have taken: its outcome is not known. Only a write on-premises Exchange refused, with the
                    // read-back showing what the room held before it, is known not to have been made.
                    var asBefore = recipient.MailTipReported && string.Equals(shown, recipient.MailTip, StringComparison.Ordinal);
                    if (writeError is not null)
                    {
                        var failed = OnPremCommandFailed(cmdlet, writeError);
                        if (readError is not null)
                        {
                            _logger.LogError(writeError, "On-premises mail tip write for {Room} on {Object}: {Cmdlet} failed, and reading the mail tip back afterwards failed too: {ReadError}", roomEmail, recipient.ObjectGuid, cmdlet, readError);
                            return new DirectoryWriteResult($"{failed} Reading the mail tip back afterwards failed too: {readError}", null, null, Sent: true, Unknown: true);
                        }
                        if (!shows)
                        {
                            var notMade = refused && asBefore;
                            _logger.LogError(writeError, "On-premises mail tip write for {Room} on {Object}: {Cmdlet} failed (refused: {Refused}); read back afterwards, the room holds {Shown}", roomEmail, recipient.ObjectGuid, cmdlet, refused, SaidTip(shown));
                            return new DirectoryWriteResult(
                                notMade
                                    ? $"{failed} Read back afterwards, the room holds {SaidTip(shown)}, as before the write."
                                    : $"{failed} Read back afterwards, the room holds {SaidTip(shown)}, not {SaidTip(asked)}; whether the write was made is not known.",
                                null, null, Sent: true, Unknown: !notMade);
                        }
                        var confirmed = $"The mail tip confirmed in place after {cmdlet} reported an error ({ResolveFailure(writeError).primary.TrimEnd('.')}): on-premises Exchange, read back, holds {SaidTip(asked)}. No directory object is recorded as written: whether this apply's write put it there is not known.";
                        _logger.LogWarning("On-premises mail tip write for {Room} on {Object}: {Confirmed}", roomEmail, recipient.ObjectGuid, confirmed);
                        return new DirectoryWriteResult(null, null, confirmed, Sent: true, Unknown: false);
                    }
                    if (readError is not null)
                    {
                        _logger.LogWarning("On-premises mail tip write for {Room} on {Object} could not be confirmed: {Error}", roomEmail, recipient.ObjectGuid, readError);
                        return new DirectoryWriteResult($"{cmdlet} was accepted, but the mail tip could not be read back from on-premises Exchange: {readError}", null, null, Sent: true, Unknown: true);
                    }
                    if (!shows)
                    {
                        _logger.LogWarning("On-premises mail tip write for {Room} on {Object} not confirmed: read back, the room holds {Shown}", roomEmail, recipient.ObjectGuid, SaidTip(shown));
                        return new DirectoryWriteResult($"{cmdlet} was accepted, but read back from on-premises Exchange the room holds {SaidTip(shown)}, not {SaidTip(asked)}; whether the write was made is not known.", null, null, Sent: true, Unknown: true);
                    }
                    return new DirectoryWriteResult(null, recipient.ObjectGuid, null, Sent: true, Unknown: false);
                }
                finally
                {
                    RemoveOnPremSession(ps);
                }
            }), _onPremThrottle);
        }
        catch (Exception ex)
        {
            // The wait for the on-premises server or the session's runspace, before anything was sent - or, once the
            // write was sent, a failure nothing above settled: then whether it was written is not known.
            _logger.LogError(ex, "On-premises mail tip write for {Room} on {Object} failed (sent: {Sent})", roomEmail, recipient.ObjectGuid, sent.Value);
            var reason = Sentence(ResolveFailure(ex).primary);
            return sent.Value
                ? new DirectoryWriteResult($"{cmdlet} was sent and its outcome could not be read: {reason}", null, null, Sent: true, Unknown: true)
                : DirectoryWriteResult.NotSent($"On-premises Exchange could not be asked, so {cmdlet} was not sent: {reason}");
        }
    }

    // The recipient's mail tip on-premises, read by the cmdlet that fits what the recipient is, by the objectGUID it was
    // bound by: exactly that recipient must answer, and its answer must carry the mail tip. An answer with no mail tip
    // property is not "no mail tip": what the room holds was not reported, so it cannot confirm a clear - or anything.
    // A throw is the caller's to settle.
    private static string? ReadOnPremMailTip(PowerShell ps, object? session, OnPremRecipient recipient)
    {
        AddOnPremRecipientRead(ps, session, recipient.ReadCmdlet, recipient.ObjectGuid, recipient.DomainController);
        System.Collections.ObjectModel.Collection<PSObject> rows;
        try
        {
            rows = Invoke(ps);
        }
        catch
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            throw;
        }

        var answered = rows.Count == 1 ? ReadListGuid(rows[0]) : null;
        if (!string.Equals(answered, recipient.ObjectGuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{rows.Count} recipient(s) answered {recipient.ReadCmdlet} for {recipient.ObjectGuid}, GUID {answered ?? "none"}");
        if (rows[0].Properties["MailTip"] is not { } mailTip)
            throw new InvalidOperationException($"{recipient.ReadCmdlet} answered without the recipient's mail tip, so what the room holds was not read");
        return MailTipText(mailTip.Value?.ToString());
    }

    /// <summary>
    /// The text of a mail tip as Exchange reports it, for comparing with the text that was sent: Exchange keeps a mail
    /// tip wrapped in <c>html</c> and <c>body</c> tags and may break lines around them, so those tags are taken off,
    /// entities decoded, and a run of white space read as one space. Null for no mail tip. Pure, for unit testing.
    /// </summary>
    /// <remarks>
    /// *Assumption, documented behaviour, not probed - no Exchange call is made here:* that the wrapper is those two tags
    /// and nothing else is added to the text. A tip that reads back in a shape this does not undo is told as not
    /// confirmed, never as written.
    /// </remarks>
    internal static string? MailTipText(string? reported)
    {
        if (string.IsNullOrWhiteSpace(reported))
            return null;
        var text = System.Net.WebUtility.HtmlDecode(MailTipWrapper.Replace(reported, " "));
        text = WhiteSpaceRun.Replace(text, " ").Trim();
        return text.Length == 0 ? null : text;
    }

    private static readonly System.Text.RegularExpressions.Regex MailTipWrapper =
        new(@"</?(html|body)\b[^>]*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex WhiteSpaceRun =
        new(@"\s+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // What a failed on-premises Exchange command is told as: that the account's role does not let it name a domain
    // controller on the cmdlet, when the parameter that names one is what on-premises Exchange did not find - with what
    // to do about it, since the app does not ask again without the controller; that the module's account may not run
    // the cmdlet, when that is what Exchange answered - naming the cmdlet, at whatever point Exchange reports it; and
    // otherwise that the cmdlet failed, in Exchange's own words.
    private static string OnPremCommandFailed(string cmdlet, Exception ex)
    {
        var said = Sentence(ResolveFailure(ex).primary);
        if (LacksDomainControllerParameter(ex))
        {
            return $"The role the module's account holds on on-premises Exchange does not allow naming a domain controller on {cmdlet} (its DomainController parameter): {said} "
                + $"Give the account a management role in which {cmdlet} has the DomainController parameter, then re-apply.";
        }
        return IsMissingRights(ex)
            ? $"The module's account may not run {cmdlet} on on-premises Exchange: {said}"
            : $"{cmdlet} failed on on-premises Exchange: {said}";
    }

    /// <summary>
    /// Whether on-premises Exchange refused a command for the DomainController parameter, which names the controller the
    /// app reads and writes the room's recipient through: the session holds a cmdlet without a parameter the account's
    /// roles do not give it. Read from the failure's own words, anywhere in its chain, as
    /// <see cref="IsMissingRights"/> reads a missing right.
    /// </summary>
    /// <remarks>
    /// *Assumption, PowerShell's own error text, not probed against a live endpoint.* A refusal of the parameter in
    /// words this does not match is still told as the account's missing right, or as the cmdlet's failure.
    /// </remarks>
    internal static bool LacksDomainControllerParameter(Exception error)
    {
        static bool Says(string? text) =>
            text is not null && text.Contains("parameter name 'DomainController'", StringComparison.OrdinalIgnoreCase);

        return ExceptionsCarriedBy(error).Any(e => Says(e.Message) || (e.Data[PsErrorsDataKey] is string[] captured && captured.Any(Says)));
    }

    /// <summary>
    /// Whether on-premises Exchange refused a command because the account may not run it: the session does not hold the
    /// cmdlet, or the parameter, when the account's roles do not give it; or the directory refused the change for want
    /// of rights. Read from the failure's own words and identifiers, anywhere in its chain.
    /// </summary>
    /// <remarks>
    /// *Assumption, documented error text, not probed - no Exchange call is made here.* A refusal for missing rights in
    /// words this does not match is still told, in Exchange's own words, as the cmdlet's failure.
    /// </remarks>
    internal static bool IsMissingRights(Exception error)
    {
        static bool Says(string? text) =>
            text is not null && MissingRightsMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

        foreach (var e in ExceptionsCarriedBy(error))
        {
            if (e is CommandNotFoundException
                || Says(e.Message)
                || Says((e as IContainsErrorRecord)?.ErrorRecord?.FullyQualifiedErrorId)
                || (e.Data[PsErrorsDataKey] is string[] captured && captured.Any(Says)))
            {
                return true;
            }
        }
        return false;
    }

    private static readonly string[] MissingRightsMarkers =
    [
        "CommandNotFoundException", "is not recognized as", "NamedParameterNotFound", "parameter cannot be found that matches parameter name",
        "INSUFF_ACCESS_RIGHTS", "Insufficient access rights", "Access is denied", "Access denied", "sufficient permissions", "write scope",
    ];

    private static string RoomTypeNoDirectoryObject(string roomEmail) =>
        $"'{roomEmail}' is synchronized from on-premises, but no on-premises Active Directory object was validated for it, so the room type cannot be written there.";

    // -------------------------------------------------------------------------
    // CSV parsing - shared, testable. Email selection matches SetupRoomType.ps1:
    // first non-blank identifier column wins; no '@' requirement (Exchange
    // resolves SMTP/alias/DN/canonical). Skipped rows carry a reason and the
    // header names found, and are never silently dropped.
    // -------------------------------------------------------------------------

    // Identity columns in priority order. PrimarySmtpAddress first yields the
    // cleanest resolution + display name; Identity (often a canonical name in
    // Exchange exports) is the documented primary column and resolves fine too.
    private static readonly string[] IdentityColumns =
        ["PrimarySmtpAddress", "Identity", "EmailAddress", "Mail", "Email"];

    private static string? SelectIdentity(CsvReader csv)
    {
        foreach (var col in IdentityColumns)
        {
            if (csv.TryGetField<string>(col, out var val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }
        return null;
    }

    private static CsvReader OpenCsv(Stream stream)
    {
        var reader = new StreamReader(stream);
        var cfg = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HeaderValidated = null,
            MissingFieldFound = null
        };
        var csv = new CsvReader(reader, cfg);
        return csv;
    }

    /// <summary>
    /// Parse the Room Finder bulk CSV. Returns one result per data row, in file
    /// order. A result is either a populated row or a skip with a reason.
    /// </summary>
    public static async Task<List<FinderCsvParseResult>> ParseFinderCsvAsync(Stream stream)
    {
        var results = new List<FinderCsvParseResult>();
        using var csv = OpenCsv(stream);
        await csv.ReadAsync();
        csv.ReadHeader();
        var columns = csv.HeaderRecord?.ToList() ?? [];
        int rowNum = 1;

        while (await csv.ReadAsync())
        {
            var email = SelectIdentity(csv);
            if (string.IsNullOrWhiteSpace(email))
            {
                results.Add(new FinderCsvParseResult
                {
                    RowIndex = rowNum++,
                    SkipReason = "Missing identity - no value in any of: " + string.Join(", ", IdentityColumns),
                    AvailableColumns = columns
                });
                continue;
            }

            results.Add(new FinderCsvParseResult
            {
                RowIndex = rowNum++,
                AvailableColumns = columns,
                Row = new FinderCsvRow
                {
                    Email = email,
                    City = csv.GetField("City")?.Trim() ?? "",
                    CountryOrRegion = csv.GetField("CountryOrRegion")?.Trim() ?? "",
                    State = csv.GetField("State")?.Trim() ?? "",
                    Building = csv.GetField("Building")?.Trim() ?? "",
                    Capacity = int.TryParse(csv.GetField("Capacity")?.Trim(), out var c) ? c : 1,
                    Floor = csv.GetField("Floor")?.Trim() ?? "",
                    FloorLabel = csv.GetField("FloorLabel")?.Trim() ?? "",
                    DisplayDeviceName = csv.GetField("DisplayDeviceName")?.Trim() ?? "",
                    VideoDeviceName = csv.GetField("VideoDeviceName")?.Trim() ?? "",
                    TimeZone = csv.GetField("TimeZone")?.Trim() ?? ""
                }
            });
        }

        return results;
    }

    /// <summary>
    /// Parse the Room Type bulk CSV. Returns one result per data row, in file
    /// order. A result is either a populated row or a skip with a reason
    /// (missing identity, or an invalid RemoveExistingPermissions value).
    /// </summary>
    public static async Task<List<TypeCsvParseResult>> ParseTypeCsvAsync(Stream stream)
    {
        var results = new List<TypeCsvParseResult>();
        using var csv = OpenCsv(stream);
        await csv.ReadAsync();
        csv.ReadHeader();
        var columns = csv.HeaderRecord?.ToList() ?? [];
        int rowNum = 1;

        while (await csv.ReadAsync())
        {
            var email = SelectIdentity(csv);
            if (string.IsNullOrWhiteSpace(email))
            {
                results.Add(new TypeCsvParseResult
                {
                    RowIndex = rowNum++,
                    SkipReason = "Missing identity - no value in any of: " + string.Join(", ", IdentityColumns),
                    AvailableColumns = columns
                });
                continue;
            }

            var removePermField = csv.GetField("RemoveExistingPermissions")?.Trim();
            bool removePerm = false;
            if (!string.IsNullOrWhiteSpace(removePermField))
            {
                if (string.Equals(removePermField, "True", StringComparison.OrdinalIgnoreCase))
                    removePerm = true;
                else if (!string.Equals(removePermField, "False", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new TypeCsvParseResult
                    {
                        RowIndex = rowNum++,
                        SkipReason = $"Invalid value '{removePermField}' for RemoveExistingPermissions. Use True or False.",
                        AvailableColumns = columns
                    });
                    continue;
                }
            }

            var site = csv.GetField("Site")?.Trim();
            results.Add(new TypeCsvParseResult
            {
                RowIndex = rowNum++,
                AvailableColumns = columns,
                Row = new TypeCsvRow
                {
                    Email = email,
                    Type = csv.GetField("Type")?.Trim() ?? "",
                    TimeZone = csv.GetField("TimeZone")?.Trim() ?? "",
                    Site = string.IsNullOrWhiteSpace(site) ? "none" : site,
                    Arbiter = csv.GetField("Arbiter")?.Trim() ?? "",
                    RemoveExistingPermissions = removePerm
                }
            });
        }

        return results;
    }

    // -------------------------------------------------------------------------
    // Preview builders for the UI
    // -------------------------------------------------------------------------

    /// <param name="room">
    /// The room as the preview read it, for what the apply will do with its mail tip (<see cref="PlanMailTip"/>); null
    /// for a row whose room was not read, which shows the type's own mail tip alone. A synced room's mail tip is
    /// written on-premises and decided at apply from the one it holds there: the preview decides from the one Exchange
    /// Online shows, and says so.
    /// </param>
    public RoomTypePreviewRow BuildTypePreview(
        string email, string displayName, RoomType type, string timezone,
        string site, string arbiter, bool removeExisting, RoomInfo? room = null)
    {
        var arbiterGroup = string.IsNullOrWhiteSpace(arbiter) ? ArbiterGroup : arbiter;
        var customAttr9 = BuildCustomAttribute9(type, site);
        var mailTip = GetMailTipForType(type, site) ?? "";
        var additional = GetAdditionalResponseForType(type, site) ?? "";
        // A room whose sync state was not read is refused by the apply: where its tag and mail tip would be written is
        // not known, so nothing is planned for it here either - it is not taken for a room that is not synced.
        var syncStateNotRead = room is { Synced: null };
        // Where no on-premises Exchange server is set, a synced room's mail tip is not managed here: the preview says
        // so in the apply's own sentence, from the same setting.
        var tipNotManaged = room is { Synced: true } && string.IsNullOrWhiteSpace(_onPremServerUri);
        var mailTipAction = room is null
            ? mailTip
            : syncStateNotRead
                ? "Not known: whether the room is synchronized from on-premises was not read"
                : tipNotManaged
                    ? MailTipNotManaged(MailTipText(mailTip), (room.MailTipReported, MailTipText(room.MailTip)))
                    : PlanMailTip(type, site, room.MailTip, room.MailTipReported, onPremises: room.Synced == true).Planned
                        + (room.Synced == true ? " - as Exchange Online shows the room's mail tip; the apply decides from the one on-premises" : "");

        var preview = new RoomTypePreviewRow
        {
            Email = email,
            DisplayName = displayName,
            Type = type,
            TimeZone = timezone,
            Site = site,
            Arbiter = arbiterGroup,
            RemoveExistingPermissions = removeExisting || type == RoomType.CEO,
            MailTip = mailTip,
            MailTipAction = mailTipAction,
            AdditionalResponse = additional,
            CustomAttribute9Tag = customAttr9,
            RoomResolved = true
        };

        // Build permission preview
        var (defaultRights, anonRights) = GetDefaultAnonymousRights(type);
        preview.DefaultCalPermission = defaultRights;
        preview.AnonymousCalPermission = anonRights;
        preview.BookInPolicyGroups = GetBookInPolicyGroups(type, site, arbiterGroup);
        preview.CalendarPermissions = GetCalendarPermissionPreviews(type, site, arbiterGroup);

        if (syncStateNotRead)
            preview.Warnings.Add("Whether the room is synchronized from on-premises was not read, so where its room type and mail tip would be written is not known: the apply will refuse this row.");
        if (tipNotManaged && MailTipText(mailTip) is not null)
            preview.Warnings.Add("No on-premises Exchange server is set (OnPremExchange:ServerUri), so the type's mail tip cannot be set on this synced room: the apply will be Partial.");
        if (type == RoomType.CEO)
            preview.Warnings.Add("CEO type always removes all existing calendar permissions.");
        if (removeExisting && type != RoomType.CEO)
            preview.Warnings.Add("Existing calendar permissions will be removed before applying new ones.");

        // Signal (don't throw) when the module isn't configured - Apply will fail closed.
        var missingGroups = FindMissingRequiredGroups(key => _moduleConfig.GetValue(ModuleId, key));
        if (missingGroups.Count > 0)
            preview.Warnings.Add($"Module not configured: set {string.Join(", ", missingGroups)} in Module Config before applying.");

        return preview;
    }

    // -------------------------------------------------------------------------
    // Type-specific settings - mirrors SetupRoomType.ps1 switch block
    // -------------------------------------------------------------------------

    private void ApplyTypeSpecificProcessingSettings(
        PowerShell procCmd, RoomType type, string site,
        string arbiterEmail, string execCoord)
    {
        switch (type)
        {
            case RoomType.Standard:
                procCmd.AddParameter("AllBookInPolicy", true);
                procCmd.AddParameter("AddAdditionalResponse", false);
                procCmd.AddParameter("BookingWindowInDays", 180);
                procCmd.AddParameter("ProcessExternalMeetingMessages", false);
                break;

            case RoomType.Video:
                procCmd.AddParameter("AllBookInPolicy", true);
                procCmd.AddParameter("AddAdditionalResponse", true);
                procCmd.AddParameter("AdditionalResponse", VideoRoomResponse);
                procCmd.AddParameter("BookingWindowInDays", 180);
                procCmd.AddParameter("ProcessExternalMeetingMessages", false);
                break;

            case RoomType.Restricted:
                procCmd.AddParameter("AllBookInPolicy", false);
                procCmd.AddParameter("AddAdditionalResponse", true);
                procCmd.AddParameter("BookingWindowInDays", 180);
                procCmd.AddParameter("ProcessExternalMeetingMessages", site == "ADGT");
                if (site == "ADGT")
                {
                    procCmd.AddParameter("BookInPolicy", new[] { AdgtAdminsGroup, ExecVPsGroup, ExecAdminsGroup, arbiterEmail, execCoord });
                    procCmd.AddParameter("AdditionalResponse", AdgtRestrictedRoomResponse);
                    procCmd.AddParameter("ResourceDelegates", AdgtAdminsGroup);
                }
                else
                {
                    procCmd.AddParameter("BookInPolicy", new[] { ConfAdminsGroup, ExecVPsGroup, ExecAdminsGroup, arbiterEmail, execCoord });
                    procCmd.AddParameter("AdditionalResponse", RestrictedRoomResponse);
                }
                break;

            case RoomType.Exception:
                procCmd.AddParameter("AllBookInPolicy", false);
                procCmd.AddParameter("BookInPolicy", new[] { ExceptionGroup });
                procCmd.AddParameter("AddAdditionalResponse", false);
                procCmd.AddParameter("BookingWindowInDays", 1080);
                procCmd.AddParameter("ProcessExternalMeetingMessages", false);
                break;

            case RoomType.CEO:
                procCmd.AddParameter("AllBookInPolicy", false);
                procCmd.AddParameter("BookInPolicy", new[] { CeoGroup });
                procCmd.AddParameter("AddAdditionalResponse", true);
                procCmd.AddParameter("AdditionalResponse", CeoRoomResponse);
                procCmd.AddParameter("BookingWindowInDays", 1080);
                procCmd.AddParameter("ProcessExternalMeetingMessages", true);
                break;

            case RoomType.Executive:
                procCmd.AddParameter("AllBookInPolicy", false);
                procCmd.AddParameter("BookInPolicy", new[] { ExecVPsGroup, ExecAdminsGroup, execCoord });
                procCmd.AddParameter("AddAdditionalResponse", true);
                procCmd.AddParameter("AdditionalResponse", ExecRoomResponse);
                procCmd.AddParameter("BookingWindowInDays", 1080);
                procCmd.AddParameter("ProcessExternalMeetingMessages", true);
                break;
        }
    }

    // The calendar permissions a type sets, in the order they are sent.
    private IEnumerable<(string User, string AccessRights)> CalendarPermissionsForType(RoomType type, string site, string arbiterEmail)
    {
        switch (type)
        {
            case RoomType.Standard:
                yield return ("Anonymous", "AvailabilityOnly");
                yield return ("Default", "LimitedDetails");
                yield return (arbiterEmail, "Editor");
                yield return (ExecAdminsGroup, "Reviewer");
                yield return (ExecVPsGroup, "Editor");
                break;

            case RoomType.Video:
                yield return ("Anonymous", "AvailabilityOnly");
                yield return ("Default", "LimitedDetails");
                yield return (arbiterEmail, "Editor");
                yield return (ExecAdminsGroup, "Reviewer");
                yield return (ExecVPsGroup, "Editor");
                break;

            case RoomType.Restricted:
                yield return ("Anonymous", "AvailabilityOnly");
                yield return ("Default", "AvailabilityOnly");
                yield return (ExecAdminsGroup, "Editor");
                yield return (ExecVPsGroup, "Editor");
                yield return (arbiterEmail, "Editor");
                if (site == "ADGT")
                    yield return (AdgtAdminsGroup, "Editor");
                break;

            case RoomType.Exception:
                yield return ("Anonymous", "Reviewer");
                yield return ("Default", "Reviewer");
                yield return (ConfAdminsGroup, "Editor");
                break;

            case RoomType.CEO:
                yield return ("Anonymous", "None");
                yield return ("Default", "None");
                yield return (CeoGroup, "Editor");
                break;

            case RoomType.Executive:
                yield return ("Anonymous", "AvailabilityOnly");
                yield return ("Default", "AvailabilityOnly");
                yield return (ExecAdminsGroup, "Editor");
                yield return (ExecVPsGroup, "Editor");
                break;
        }
    }

    /// <summary>
    /// What became of one calendar permission: whether it is in place, and the failure's words when it is not or when it
    /// is not known.
    /// </summary>
    /// <param name="AlreadyInPlace">
    /// Set for a permission that is in place without this apply having written it - Exchange Online refused the Add, and
    /// the read after it shows the rights asked for: the permission as a result lists it, with Exchange Online's words.
    /// </param>
    /// <param name="AfterLostReply">
    /// True for a permission whose command was sent and not answered, and that the read after it shows in place: done, and
    /// not known to be written by this apply.
    /// </param>
    private readonly record struct PermissionAnswer(WriteAnswer Answer, string? Error, string? AlreadyInPlace = null, bool AfterLostReply = false);

    /// <summary>
    /// A type's calendar permissions as they went: how many this apply set, how many the type has, the one whose
    /// outcome is not known - the apply stops there - and those that are in place without this apply having written them.
    /// </summary>
    /// <param name="Withheld">Why the permission the operator's permission refused at its ask was not attempted, when one was.</param>
    /// <param name="Refused">How many were sent and refused before the run ended.</param>
    /// <param name="AfterLostReply">Those sent, not answered, and read back in place, as a result lists them; not counted in <paramref name="Set"/>.</param>
    private readonly record struct PermissionRun(int Set, int Total, (string User, string Error)? Unanswered, List<string> AlreadyInPlace,
        List<string> AfterLostReply, string? Withheld = null, int Refused = 0);

    // A calendar permission as a result lists it.
    private static string PermissionOf(string user) => $"the calendar permission of {user}";

    // The type's calendar permissions, each set in turn, stopping at a permission whose outcome is not known, or that the
    // operator's permission refused at its ask: the session is not asked for the ones after it. The arbiter group's
    // permission is handed the names Exchange Online may quote that group by - the one grantee the apply has read.
    private PermissionRun SetCalendarPermissionsForType(
        PowerShell ps, ConnectionErrorTracker tracker,
        string calFolderPath, RoomType type, string site,
        string arbiterEmail, IReadOnlyCollection<string> arbiterEchoedAs, RoomOperationResult result, CommandRecheck? recheck,
        WriteLedger? ledger = null)
    {
        var permissions = CalendarPermissionsForType(type, site, arbiterEmail).ToList();
        var set = 0;
        var refused = 0;
        var alreadyInPlace = new List<string>();
        var afterLostReply = new List<string>();
        foreach (var (user, accessRights) in permissions)
        {
            var permission = SetCalendarPermission(ps, tracker, calFolderPath, user, accessRights, result,
                string.Equals(user, arbiterEmail, StringComparison.OrdinalIgnoreCase) ? arbiterEchoedAs : null, recheck, ledger);
            if (permission.AlreadyInPlace is { } inPlace)
                alreadyInPlace.Add(inPlace);
            else if (permission.AfterLostReply)
                afterLostReply.Add(PermissionOf(user));
            else if (permission.Answer == WriteAnswer.Taken)
                set++;
            else if (permission.Answer == WriteAnswer.Refused)
                refused++;
            if (permission.Answer == WriteAnswer.Unanswered)
                return new PermissionRun(set, permissions.Count, (user, permission.Error!), alreadyInPlace, afterLostReply, Refused: refused);
            if (permission.Answer == WriteAnswer.Withheld)
                return new PermissionRun(set, permissions.Count, null, alreadyInPlace, afterLostReply, permission.Error, refused);
        }
        return new PermissionRun(set, permissions.Count, null, alreadyInPlace, afterLostReply, Refused: refused);
    }

    // One calendar permission: its step, and what became of it, said by the command that decided it. Set first, as
    // Calendar Permissions sends it: an entry that exists - Default and Anonymous always do - is set, and nothing about
    // that depends on how a refusal is read. Only when Exchange Online answers the Set that the user holds no entry on
    // the folder is an Add sent - the one refusal an Add follows, recognised by the piece Calendar Permissions
    // recognises it by (CalendarPermissionService.AnsweredNoPermissionEntry). Any other refusal of the Set is the
    // permission's answer, and no Add follows it: an Add would meet the same refusal, or hide it. A Set, or an Add, that
    // was sent and not answered leaves the permission not known, and nothing follows it. Where the apply holds a name
    // Exchange Online may quote the user by other than the one sent (echoedAs), the recogniser is handed it, so that
    // the answer is told whatever that name holds.
    private static PermissionAnswer SetCalendarPermission(
        PowerShell ps, ConnectionErrorTracker tracker,
        string calFolderPath, string user, string accessRights,
        RoomOperationResult result, IReadOnlyCollection<string>? echoedAs = null, CommandRecheck? recheck = null,
        WriteLedger? ledger = null)
    {
        var stage = $"Permission: {user} -> {accessRights}";
        ps.AddCommand("Set-MailboxFolderPermission")
          .AddParameter("Identity", calFolderPath)
          .AddParameter("AccessRights", accessRights)
          .AddParameter("User", user)
          .AddParameter("ErrorAction", "Stop");
        Func<Exception, ConnectionErrorTracker, bool> answeredNoEntry = echoedAs is { Count: > 0 }
            ? (failure, sentOn) => CalendarPermissionService.AnsweredNoPermissionEntry(failure, sentOn, echoedAs)
            : CalendarPermissionService.AnsweredNoPermissionEntry;
        var set = SendWrite(ps, tracker, answeredNoEntry, recheck, ledger);
        if (set.Answer == WriteAnswer.Taken)
        {
            result.Steps.Add(new RoomOperationStep { Stage = stage, Success = true });
            return new PermissionAnswer(WriteAnswer.Taken, null);
        }
        if (set.Answer == WriteAnswer.Withheld)
        {
            result.Steps.Add(new RoomOperationStep { Stage = stage, Success = false, Error = set.Error });
            return new PermissionAnswer(WriteAnswer.Withheld, set.Error);
        }

        // A command whose outcome is not known may have taken, so the permission is read back before it is given up as
        // not known. In place at the rights asked for, the permission is done: its step says why the command's own
        // outcome was not known - no answer came back, or an error did that does not show it - and that the read shows
        // the permission, and the apply carries on. Anything else - a read that fails included - leaves it not known,
        // and the apply stops there.
        PermissionAnswer NotAnswered(string command, string asked, SentWrite sent, string after = "")
        {
            var (inPlace, read, _) = ReadPermissionBack(ps, tracker, calFolderPath, user, accessRights, echoedAs);
            result.Steps.Add(inPlace
                ? new RoomOperationStep
                {
                    Stage = stage,
                    Success = true,
                    Error = $"{command} was sent, and {sent.NotKnownBecause} Read back, the permission is in place.",
                }
                : new RoomOperationStep
                {
                    Stage = stage,
                    Success = false,
                    NotConfirmed = true,
                    Error = $"Whether the permission was {asked} is not known: {sent.NotKnownBecause} {read}{after}",
                });
            return inPlace ? new PermissionAnswer(WriteAnswer.Taken, null, AfterLostReply: true) : new PermissionAnswer(WriteAnswer.Unanswered, sent.StoppedOn);
        }

        if (!set.Named)
        {
            if (set.Answer == WriteAnswer.Unanswered)
                return NotAnswered("Set-MailboxFolderPermission", "set", set);
            result.Steps.Add(new RoomOperationStep { Stage = stage, Success = false, Error = $"Set-MailboxFolderPermission was refused: {set.Said}" });
            return new PermissionAnswer(set.Answer, set.Error);
        }

        ps.AddCommand("Add-MailboxFolderPermission")
          .AddParameter("Identity", calFolderPath)
          .AddParameter("AccessRights", accessRights)
          .AddParameter("User", user)
          .AddParameter("ErrorAction", "Stop");
        Func<Exception, ConnectionErrorTracker, bool> answeredExists =
            (failure, sentOn) => CalendarPermissionService.AnsweredExistingPermissionEntry(failure, sentOn, echoedAs);
        var add = SendWrite(ps, tracker, answeredExists, recheck, ledger);
        // An Add that did not grant the permission keeps both commands' words: its own, and the Set's answer it followed.
        var followed = $" It followed Set-MailboxFolderPermission, which answered: {Sentence(set.Said)}";
        if (add.Answer == WriteAnswer.Withheld)
        {
            result.Steps.Add(new RoomOperationStep { Stage = stage, Success = false, Error = $"Add-MailboxFolderPermission: {add.Error}{followed}" });
            return new PermissionAnswer(WriteAnswer.Withheld, add.Error);
        }
        if (add.Answer == WriteAnswer.Unanswered)
            return NotAnswered("Add-MailboxFolderPermission", "added", add, followed);
        // Exchange Online answered the Add that the user already holds an entry, in whatever shape the answer came: this
        // apply wrote nothing, and the entry is read back. At the rights asked for, the permission is in place without
        // having been written here. At other rights, or none, it is not in place, and nothing was written. A read that
        // fails leaves it not confirmed, and the apply stops there.
        if (add.Named)
        {
            var (held, shown, readBack) = ReadPermissionBack(ps, tracker, calFolderPath, user, accessRights, echoedAs);
            if (held)
            {
                result.Steps.Add(new RoomOperationStep
                {
                    Stage = stage,
                    Success = true,
                    Error = $"Add-MailboxFolderPermission was refused: {Sentence(add.Said)} Read back, the permission is in place: it is not counted as written by this apply.{followed}",
                });
                return new PermissionAnswer(WriteAnswer.Taken, null, $"the calendar permission of {user} ({add.Said.Trim().TrimEnd('.')})");
            }
            var answered = $"Add-MailboxFolderPermission answered that the user already holds an entry: {Sentence(add.Said)} {shown}";
            if (readBack)
            {
                var notThis = $"This permission was not written by this apply, and {accessRights}, the level asked for, is not in place.";
                result.Steps.Add(new RoomOperationStep { Stage = stage, Success = false, Error = $"{answered} {notThis}{followed}" });
                return new PermissionAnswer(WriteAnswer.Refused, $"{answered} {notThis}");
            }
            result.Steps.Add(new RoomOperationStep { Stage = stage, Success = false, NotConfirmed = true, Error = $"Whether the permission is in place is not confirmed. {answered}{followed}" });
            return new PermissionAnswer(WriteAnswer.Unanswered, $"Whether the calendar permission of {user} is in place is not confirmed. {answered}");
        }
        // Any other refused Add is read back as well. Exchange Online refuses an Add for an entry that is already there, and the
        // Exchange Online module sends a request again by itself on some server errors, so that refusal can follow an
        // entry its own first try made. The read decides: with the rights asked for in place, the permission is in
        // place - by Exchange Online's answer and the read, not as written by this apply - and its step says so. With
        // anything else read back, the refusal stands as it is.
        if (add.Answer == WriteAnswer.Refused && ReadPermissionBack(ps, tracker, calFolderPath, user, accessRights, echoedAs).InPlace)
        {
            result.Steps.Add(new RoomOperationStep
            {
                Stage = stage,
                Success = true,
                Error = $"Add-MailboxFolderPermission was refused: {Sentence(add.Said)} Read back, the permission is in place: it is not counted as written by this apply.{followed}",
            });
            return new PermissionAnswer(WriteAnswer.Taken, null, $"the calendar permission of {user} ({add.Said.Trim().TrimEnd('.')})");
        }
        result.Steps.Add(new RoomOperationStep
        {
            Stage = stage,
            Success = add.Answer == WriteAnswer.Taken,
            Error = add.Answer == WriteAnswer.Taken
                ? "Granted by Add-MailboxFolderPermission: Set-MailboxFolderPermission answered that the user held no entry on the folder."
                : $"Add-MailboxFolderPermission was refused: {Sentence(add.Said)}{followed}",
        });
        return new PermissionAnswer(add.Answer, add.Error);
    }

    // A calendar permission read back after a command for it was sent and not answered: whether the user holds exactly
    // the rights asked for on the folder, and otherwise what the read showed, in words - what the user holds, that the
    // user holds no entry, or that the read failed too. The user's entry is asked for by the identity the command was
    // sent with, which Exchange resolves. Exchange's answer that the user holds no entry is a reading, told by the
    // piece that recognises it for a Set. A failure of that read which is not so recognised is not taken for an
    // unreadable folder on its words: the folder is listed - a read that does not fail for an entry that is not there
    // - and when it answers, the step says that the folder was read, what Exchange Online answered for the user, and
    // whose entries the folder holds. Reading the permission back failed only when the folder cannot be listed either,
    // or the read for the user was not answered at all.
    // Read is whether the read showed what the user holds - the rights, or that the user holds no entry - and so is false
    // whenever Exchange Online did not return the user's entry.
    private static (bool InPlace, string Said, bool Read) ReadPermissionBack(
        PowerShell ps, ConnectionErrorTracker apply, string calFolderPath, string user, string accessRights, IReadOnlyCollection<string>? echoedAs = null)
    {
        const string NoEntry = "Read back afterwards, the user holds no entry on the folder.";
        ps.AddCommand("Get-MailboxFolderPermission")
          .AddParameter("Identity", calFolderPath)
          .AddParameter("User", user)
          .AddParameter("ErrorAction", "Stop");
        var own = new ConnectionErrorTracker();
        try
        {
            var rows = Invoke(ps, own).Where(row => row is not null).Select(FolderRights).ToList();
            if (rows.Any(rights => rights is null))
                return (false, "Read back afterwards, Exchange Online returned the user's entry, but its access rights could not be read.", false);
            var held = rows.SelectMany(rights => rights!).ToList();
            if (held.Count == 1 && string.Equals(held[0], accessRights, StringComparison.OrdinalIgnoreCase))
                return (true, "", true);
            return (false, held.Count == 0 ? NoEntry : $"Read back afterwards, the user holds {string.Join(", ", held)} on the folder, not {accessRights}.", true);
        }
        catch (Exception ex) when (CalendarPermissionService.AnsweredNoPermissionEntry(ex, own, echoedAs ?? []))
        {
            return (false, NoEntry, true);
        }
        catch (Exception ex)
        {
            var failed = Sentence(ResolveFailure(ex).primary);
            if (ReadFailure(ex, own) != FailureReading.AnswerLost && FolderEntryHolders(ps, apply, calFolderPath) is { } holders)
            {
                var held = holders.Count == 0 ? "holds no entries" : $"holds entries for: {string.Join(", ", holders)}";
                return (false, $"Read back afterwards, Exchange Online did not return the user's entry: {failed} The folder itself was read, and {held}.", false);
            }
            return (false, $"Reading the permission back failed too: {failed}", false);
        }
        finally
        {
            CalendarPermissionService.Carry(own, apply);
        }
    }

    // The users who hold an entry on a calendar folder, each as Exchange lists it - the read the removal of a room's
    // existing permissions lists them by, which answers the entries there are and fails for none that is missing. Null
    // when the folder could not be listed.
    private static List<string>? FolderEntryHolders(PowerShell ps, ConnectionErrorTracker apply, string calFolderPath)
    {
        ps.AddCommand("Get-MailboxFolderPermission")
          .AddParameter("Identity", calFolderPath)
          .AddParameter("ErrorAction", "Stop");
        var own = new ConnectionErrorTracker();
        try
        {
            return [.. Invoke(ps, own).Select(FolderUser).Where(holder => holder.Length > 0)];
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            CalendarPermissionService.Carry(own, apply);
        }
    }

    // The user one folder permission row is held by, as Exchange names it.
    private static string FolderUser(PSObject row) => row.Properties["User"]?.Value?.ToString() ?? "";

    // The rights one folder permission row holds, each by its own text, read as Calendar Permissions reads them
    // (CalendarPermissionService.AccessRightsOf) in every shape Exchange answers them in: a collection, one text, or one
    // right, live or deserialized. Null when the row's rights cannot be read - no rights on the row, or any one right
    // without a text of its own - which is never taken for an entry that holds no rights, for no entry at all, or for
    // the rights the readable ones name.
    private static List<string>? FolderRights(PSObject row)
    {
        var value = row.Properties["AccessRights"]?.Value;
        if (value is null)
            return null;
        // Each right as the shared reader takes the value apart, so that one it drops for having no text is seen here.
        List<object?> each = value switch
        {
            string or PSObject { BaseObject: string } => [value],
            PSObject { BaseObject: System.Collections.IEnumerable many } => [.. many.Cast<object?>()],
            System.Collections.IEnumerable many => [.. many.Cast<object?>()],
            _ => [value],
        };
        if (each.Count == 0 || each.Any(right => string.IsNullOrWhiteSpace(right?.ToString())))
            return null;
        var rights = CalendarPermissionService.AccessRightsOf(row);
        return rights.Count == 0 ? null : rights;
    }

    // virtual: a test seam (aud-a2d) so the Active Directory steps can be driven against an
    // in-process runspace of stand-ins. No behaviour change: this is the runspace the AD steps
    // below opened for themselves - since sweep item 28 once per row, by its directory session.
    protected virtual Runspace OpenDirectoryRunspace()
    {
        var runspace = DirectorySessionPool.DefaultRunspace();
        runspace.Open();
        return runspace;
    }

    // aud-a2x. The module's AD credential for one of the four directory paths, and why there is none when there is none.
    // The base's GetModuleCredentialsAsync returns only the credential, so every path refused a lookup that returned none
    // with "not configured (set the AD Delinea Secret ID)" - also when the ID was set and the module's config could not be
    // read, or Delinea returned nothing for it. The credential service now says which, and the refusal says it. With no
    // credential service (a host that registered none, which the base allows) there is nothing to say why: the base's
    // lookup logs that and returns none, refused as not configured, as this file always did. Virtual, as the base's lookup
    // is, for the tests. kd-59: the token goes on to the vault (kd-37's seam), which throws when it is cancelled; a request
    // that times out with nobody cancelling is still no credential. Each path names its token - the two preflights the
    // page's, the two writes none (SetRoomMetadataAndListAsync says why).
    protected virtual async Task<ModuleCredentialLookup> LookupDirectoryCredentialAsync(string purpose, CancellationToken cancellationToken)
    {
        if (_moduleCredentials is not null)
            return await _moduleCredentials.LookupCredentialsAsync(ModuleId, purpose, cancellationToken);

        var credentials = await GetModuleCredentialsAsync(purpose, cancellationToken);
        return new ModuleCredentialLookup(
            credentials, credentials is null ? ModuleCredentialFailure.SecretIdNotSet : ModuleCredentialFailure.None);
    }

    // aud-a2x. The clause each path's credential refusal opens with, for why the lookup returned none; each path adds its
    // own tail, and the preflights " Nothing was written.". The operator is sent to set the AD Delinea Secret ID only when
    // none is set - those words, and so each path's refusal then, are as before to the byte. Otherwise the clause names the
    // category, and points to the application log, where DelineaService (every null return of its secret lookup) or the
    // credential service (an unreadable module config) has written the precise reason; no secret or response body is in
    // either clause.
    // PlatformCutover: secretIdField is the field's label as this instance's Module Config shows the one it reads; on the
    // old vault it is "AD Delinea Secret ID" and each clause is what it was.
    internal static string DirectoryCredentialRefusal(ModuleCredentialFailure failure, string secretIdField = "AD Delinea Secret ID") => failure switch
    {
        ModuleCredentialFailure.NotReturned =>
            $"The on-prem AD credential for Conference Rooms could not be read from Delinea: the {secretIdField} is set, but Delinea returned no credential for it (the application log has its reason)",
        ModuleCredentialFailure.ConfigUnreadable =>
            $"The on-prem AD credential for Conference Rooms could not be read: the module's configuration could not be read, so neither could its {secretIdField} (the application log records it)",
        _ => $"On-prem AD credential is not configured for Conference Rooms (set the {secretIdField} in Module Config)",
    };

    private string DirectoryCredentialRefusal(ModuleCredentialLookup lookup) =>
        DirectoryCredentialRefusal(lookup.Failure, _moduleConfig?.SecretIdFieldName("AD Delinea Secret ID") ?? "AD Delinea Secret ID");

    /// <summary>
    /// The clause a pre-check's refusal opens with when the credential lookup itself threw: the credential could not be
    /// read. It carries nothing of the throw - a secret store's own words stay in the application log, where the pre-check
    /// writes them with the room and the purpose.
    /// </summary>
    internal const string DirectoryCredentialLookupFailed =
        "The on-prem AD credential for Conference Rooms could not be read: the lookup failed (the application log has its reason)";

    // Refusal for an AD step with no validated object to write. A cloud-only room has none: the
    // gate found no on-premises object behind it, so there is nothing City/State/Country or an
    // on-prem list membership could be written to.
    private static string NoDirectoryObject(string roomEmail, string what) =>
        $"No on-premises Active Directory object was validated for '{roomEmail}' (a cloud-only room has none), so {what}.";

    // Writes the dir-synced location attributes (City/State/Country) on the on-prem AD
    // object via Set-ADUser. These attributes are AD-mastered, so EXO Set-User rejects them
    // ("being synchronized from your on-premises organization") - the root cause of the
    // Room Finder apply failure (docs/ConferenceRooms-RoomFinderMetadataApply-Plan.md).
    // Returns (null, the objectGUID written, null) once the attributes Set-ADUser wrote have read
    // back as written (aud-a2p); (null, null, null) when there is nothing to write; (null, null, a
    // detail) when Set-ADUser reported an error and the attributes read back as written all the
    // same - values in place this row is not known to have written (aud-a2q); and (the failure
    // message for the row, null, null) otherwise - the object is reported only by a write known to
    // have happened (aud-a2g). It writes through the server the preflight below proved (aud-a2q).
    // Runs in an AD runspace, as the Comms-10k service's directory reads do, not through
    // the EXO pool - since sweep item 28 the row's one directory session (ConferenceRoomDirectorySession).
    //
    // aud-a2d. The object is the one ConferenceRoomBinder bound the room's mailbox to - the one
    // account in the forest holding the on-premises SID Microsoft Graph reports for the room
    // (docs/ProtectedPrincipalIdentifiers-Plan.md C.2, D.2) - written by that objectGUID. It used
    // to be found by matching the TYPED string against userPrincipalName, on
    // the reasoning that UPN equals the address "in this environment"; a different object holding
    // the typed string as its UPN was written, and nothing had checked it.
    //
    // Pre-mutation validation for the AD step. Runs every check that can be made WITHOUT
    // mutating anything - country mapping, a validated object to write, credential
    // availability, and that object being readable - so the caller can fail the row BEFORE the
    // EXO Set-Place write commits. This is the all-or-nothing guard: without it, a row whose
    // AD prerequisites are bad (unmappable country, no validated object, missing/unavailable
    // credential) would already have committed EXO metadata before failing.
    // Returns (an error message to abort the row, null), or (null, the server the write is to use)
    // when the AD write is expected to succeed - a null server when there is nothing to write or the
    // object's DN names no domain. (Two-system writes can never be fully atomic; a genuine
    // Set-ADUser failure after a passing preflight remains an inherent, accepted residual.)
    //
    // aud-a2q. "Readable" is through the server the write will use, not only through the module's
    // default. The first read has no -Server, so the default domain controller answers it, but the
    // write and its read-back go to the domain the object's DN names (aud-a2p). A domain this host
    // reaches through the default locator but not by its DNS name - or one the module credential
    // cannot use there - passed, Set-Place committed, and the routed write failed: the partial this
    // guard exists to prevent (aud-a2f). So the object is read again, by its objectGUID, through that
    // server, and the write is handed the server this read proved instead of deriving its own.
    private async Task<(string? error, string? server)> PreflightSyncedAttributesViaAdAsync(ValidatedMailbox room, string roomEmail, string city, string state, string countryOrRegion, ConferenceRoomDirectorySession directory, CancellationToken cancellationToken)
    {
        Dictionary<string, object> attrs;
        try
        {
            attrs = BuildSyncedUserAttributes(city, state, countryOrRegion);
        }
        catch (ArgumentException ex)
        {
            // aud-a2u. A refusal is logged where the path decides it, once, at Warning: the room, the list where there is
            // one, and the reason. These used to reach only the row's result and audit, so the application log held no
            // trace of why a row was refused. Not again by the row, which puts the refusal on its result - aud-a2t's
            // placement, for the resolver's refusals.
            // aud-a2v. And each of this preflight's three refusals before its runspace - this, no proven object, no
            // credential - is built without " Nothing was written.", logged so, and returned with it, as the room-list
            // preflight's are: one rule for both preflights, a refusal decided before any write saying so at its end. These
            // three said only what could not be written, so the operator read two styles for one fact. Sentence(): the
            // mapping's words are another method's.
            var refusal = Sentence(ex.Message);
            _logger.LogWarning("Set-ADUser preflight for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
            return ($"{refusal} Nothing was written.", null); // unmappable country - fail the row closed
        }

        if (attrs.Count == 0)
            return (null, null); // nothing synced to write for this row - AD step will be a no-op

        return await PreflightDirectoryWriteAsync(room, roomEmail, LocationWords, $"Set-ADUser preflight for {roomEmail}",
            NoDirectoryObject(roomEmail, "City/State/Country could not be written"), directory, cancellationToken);
    }

    /// <summary>
    /// What an attribute write on a room's AD account is called in its refusals and log lines: at the start of a sentence,
    /// inside one, in a log line, and the pronoun and verbs that agree with it.
    /// </summary>
    private sealed record DirectoryWriteWords(string Start, string Mid, string Log, string Them, string Were, string Go);

    private static readonly DirectoryWriteWords LocationWords = new("City/State/Country", "City/State/Country", "City/State/Country", "them", "were", "go");

    private static readonly DirectoryWriteWords RoomTypeWords = new("The room type", "the room type", "room type", "it", "was", "goes");

    // The checks an attribute write on the room's AD account can have made for it without writing - a validated object,
    // the module's AD credential, that object read by its objectGUID, and read again through the server the write will
    // use - for both writes this module makes there: City/State/Country (Room Finder) and the room type tag (Room Type).
    // Each caller runs it before its first Exchange Online write. Returns (the refusal, null), or (null, the server the
    // write is to use) - one domain controller of the object's domain, located here, which the write and its read-back
    // are then sent to as well; a null server when the object's DN names no domain.
    private async Task<(string? error, string? server)> PreflightDirectoryWriteAsync(ValidatedMailbox room, string roomEmail, DirectoryWriteWords words, string purpose, string noDirectoryObject, ConferenceRoomDirectorySession directory, CancellationToken cancellationToken)
    {
        if (room.DirectoryObjectGuid is not { } objectGuid)
        {
            var refusal = noDirectoryObject;
            _logger.LogWarning("Set-ADUser preflight for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
            return ($"{refusal} Nothing was written.", null);
        }

        // aud-a2v. A lookup that returns none - no secret ID, a corrupt module config, a PAM provider failing or holding an
        // incomplete secret - is logged by the credential services, whose lines name the module or the secret, and the
        // purpose only for a missing secret ID: none named the room. So this path's line names the room beside the purpose it
        // asked with, which ties it to theirs.
        // aud-a2x. And the refusal opens with why there is none (DirectoryCredentialRefusal), so an ID that is set is not
        // asked for again; for no ID its words are as before. The three paths below take the same clause.
        // A lookup that throws is a credential that could not be read, refused as one that came back as none is: nothing
        // has been written, and the refusal says so. The throw's own words go to the application log, not to the operator.
        ModuleCredentialLookup lookup;
        try
        {
            lookup = await directory.LookupAsync(() => LookupDirectoryCredentialAsync(purpose, cancellationToken)); // sweep item 28: the row's one lookup
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) // kd-59: before Set-Place, so the page's cancel ends the row here
        {
            var refusal = $"{DirectoryCredentialLookupFailed}. {words.Start} could not be written.";
            _logger.LogWarning(ex, "Set-ADUser preflight for {Room} refused the row; nothing was written: the AD credential lookup for {Purpose} failed: {Refusal}", roomEmail, purpose, refusal);
            return ($"{refusal} Nothing was written.", null);
        }
        var creds = lookup.Credentials;
        if (creds is null)
        {
            var refusal = $"{DirectoryCredentialRefusal(lookup)}. {words.Start} could not be written.";
            _logger.LogWarning("Set-ADUser preflight for {Room} refused the row; nothing was written: no AD credential was returned for {Purpose}: {Refusal}", roomEmail, purpose, refusal);
            return ($"{refusal} Nothing was written.", null);
        }

        return await Task.Run<(string? error, string? server)>(() =>
        {
            // aud-a2r. The step under way, for the catch at the end, as the write below keeps it (aud-a2q): a failure of
            // any step here read "Failed to validate the AD object before writing" with no step named. Only the steps up
            // to the object read reach that catch - the routed read further down settles its own error, in a refusal
            // naming the server - and every one of them runs before Set-Place, so nothing was written.
            var step = "opening the directory runspace";
            try
            {
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 A8 (E7): a look before each directory step
                var ps = directory.Pipeline(OpenDirectoryRunspace); // sweep item 28: the row's one runspace, cleared for this step

                // psl-8. The shared import (ActiveDirectoryModuleImport), which this file used to keep a private copy of
                // (aud-a2r's): its throw is the step's error, named by the step, and it leaves no record in the stream for
                // the object read's own HadErrors check (ConfirmDirectoryObject) to take. The other three paths import so too.
                step = "importing the ActiveDirectory module";
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 A8 (E7): a look before each directory step
                directory.EnsureImported(ActiveDirectoryModuleImport.Import); // sweep item 28: once per row

                step = "preparing the module's AD credential";
                var credential = directory.Credential(() => VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain));
                step = "reading the AD object";
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 A8 (E7): a look before each directory step
                var objectError = FindDirectoryObject(ps, objectGuid, roomEmail, credential, out var roomDn, out var foundThroughCatalog);
                // Before any write, so the refusal says nothing was written: ConfirmDirectoryObject leaves that to its
                // caller (aud-a2r), its callers on the write paths coming after Set-Place - and leaves the log line to
                // it as well (aud-a2u).
                if (objectError != null)
                {
                    _logger.LogWarning("Set-ADUser preflight for {Room} refused the row; nothing was written: {Refusal}", roomEmail, objectError);
                    return ($"{Sentence(objectError)} Nothing was written.", null);
                }

                // aud-a2q. The domain the write and its read-back go to, derived here, once.
                var domain = GroupManagementService.ServerFromDn(roomDn);
                // No domain in the DN - none at all, or no DC components - names no server, so the write
                // goes to the default domain controller: the route the read above has just taken. The
                // fallback is explicit, and logged; there is nothing further to prove.
                if (domain is null)
                {
                    // An object the default domain did not answer for was not read on the default route: nothing
                    // proved that route for it, and with no domain named there is no controller to locate.
                    if (foundThroughCatalog)
                    {
                        var refusal = $"{words.Start} could not be written for '{roomEmail}': its AD object {objectGuid} was found through the forest's global catalog with no distinguished name naming its domain ({roomDn ?? "none"}), so no domain controller can be located to write it through.";
                        _logger.LogWarning("Set-ADUser preflight for {Room} refused the row; nothing was written: {Refusal}", roomEmail, refusal);
                        return ($"{refusal} Nothing was written.", null);
                    }

                    _logger.LogWarning("Set-ADUser preflight for {Room}: the AD object {Object} was read with no distinguished name naming its domain ({Dn}), so {What} {Go} to the default domain controller, the route that read took", roomEmail, objectGuid, roomDn ?? "none", words.Mid, words.Go);
                    return (null, null);
                }

                // One domain controller of that domain, located now, for the read below, the write and its read-back. The
                // domain's name is answered by whichever controller the locator picks for each call, so a write one
                // controller took could be read back from another that does not hold it yet and told as not confirmed.
                // None located refuses the row while nothing is written: the domain's name is never used in its place.
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 A8 (E7): a look before each directory step
                var (server, locateError) = LocateDomainController(ps, domain);
                if (server is null)
                {
                    _logger.LogWarning("Set-ADUser preflight for {Room}: no domain controller of {Domain}, where {What} would be written on the AD object {Object}, could be located: {Error}", roomEmail, domain, words.Mid, objectGuid, locateError);
                    return ($"{words.Start} could not be written for '{roomEmail}': its AD object {objectGuid} is written through one domain controller of {domain}, the domain its distinguished name names, and none could be located: {Sentence(locateError ?? "the locator named none")} Nothing was written.", null);
                }

                // Exactly the object, through exactly that server, and that server confirmed writable. A controller that
                // fails either - unreachable, refused, another object or none answering, read-only - is replaced once,
                // while nothing has been written, by a freshly discovered different one, which must pass the same checks:
                // the locator can go on naming a controller that has stopped answering. Only when that fails too, or the
                // fresh discovery names no other controller, is the row refused, naming each. Once a write has been sent
                // the controller is never swapped: the write and its read-back keep the one this returns.
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 A8 (E7): a look before each directory step
                var problem = DomainControllerProblem(ps, objectGuid, server, credential);
                if (problem is null)
                    return (null, server);

                var through = $"{words.Start} could not be written for '{roomEmail}': its AD object {objectGuid} is written through {server}, a domain controller of {domain}, the domain its distinguished name names, and {problem}";
                cancellationToken.ThrowIfCancellationRequested(); // kd-58 A8 (E7): a look before each directory step
                var (another, relocateError) = LocateDomainController(ps, domain, afresh: true);
                if (another is null || string.Equals(another, server, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Set-ADUser preflight for {Room}: the domain controller {Server}, where {What} would be written on the AD object {Object}, cannot be used ({Problem}) and a fresh discovery named no other controller of {Domain}: {Error}", roomEmail, server, words.Mid, objectGuid, problem, domain, relocateError ?? "it named the same one");
                    return ($"{through} A fresh discovery named no other domain controller of {domain}{(another is null ? $": {Sentence(relocateError ?? "the locator named none")}" : ".")} Nothing was written.", null);
                }

                cancellationToken.ThrowIfCancellationRequested(); // kd-58 A8 (E7): a look before each directory step
                var anotherProblem = DomainControllerProblem(ps, objectGuid, another, credential);
                if (anotherProblem is not null)
                {
                    _logger.LogWarning("Set-ADUser preflight for {Room}: neither {Server} ({Problem}) nor the freshly discovered {Another} ({AnotherProblem}) can be used to write {What} on the AD object {Object}", roomEmail, server, problem, another, anotherProblem, words.Mid, objectGuid);
                    return ($"{through} {another}, freshly discovered in its place, was tried once and {anotherProblem} Nothing was written.", null);
                }

                _logger.LogWarning("Set-ADUser preflight for {Room}: the domain controller {Server} cannot be used ({Problem}); {What} {Go} through the freshly discovered {Another} instead", roomEmail, server, problem, words.Mid, words.Go, another);
                return (null, another);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) // kd-58 A8: the operator's cancel is no failed step
            {
                _logger.LogError(ex, "Set-ADUser preflight for {Room} on the AD object {Object}: {Step} failed; nothing was written", roomEmail, objectGuid, step);
                return ($"{words.Start} could not be validated before writing on the AD object {objectGuid}: {step} failed: {Sentence(ex.Message)} Nothing was written.", null);
            }
        });
    }

    // Also returns whether the write was sent and its effect could not be read back: the outcome is then not known,
    // and the caller tells and files it so.
    private async Task<(string? error, string? written, string? confirmed, bool unknown, WriteRefusal? withheld)> SetSyncedAttributesViaAdAsync(ValidatedMailbox room, string roomEmail, string city, string state, string countryOrRegion, string? server, ConferenceRoomDirectorySession directory,
        CommandRecheck? recheck)
    {
        // aud-a2u. The two refusals below, unlike the preflight's, are not logged: nothing reaches them. The row runs this
        // only after the preflight passed on the same room and the same fields, and BuildSyncedUserAttributes is pure, so
        // the preflight has refused - and logged - every row they could refuse. The credential's, after them, is reached
        // and logged (aud-a2v).
        Dictionary<string, object> attrs;
        try
        {
            attrs = BuildSyncedUserAttributes(city, state, countryOrRegion);
        }
        catch (ArgumentException ex)
        {
            return (ex.Message, null, null, false, null); // unmappable country - fail the row closed
        }

        if (attrs.Count == 0)
            return (null, null, null, false, null); // nothing synced to write for this row - and nothing written

        var write = await WriteDirectoryAttributesAsync(room, roomEmail, attrs, SyncedAttributesReadBack, LocationWords,
            $"Set-ADUser synced attributes for {roomEmail}", NoDirectoryObject(roomEmail, "City/State/Country could not be written"), server, directory, recheck);
        return (write.Error, write.Written, write.Confirmed, write.Unknown, write.Withheld);
    }

    /// <summary>
    /// What became of an attribute write on a room's AD account: the failure, or the objectGUID written once the values read
    /// back, or the detail of values found in place after the write reported an error. <see cref="Sent"/> says whether
    /// Set-ADUser was sent at all; <see cref="Unknown"/> that it was sent and its read-back could not be made, so whether
    /// the values are there is not known.
    /// </summary>
    private sealed record DirectoryWriteResult(string? Error, string? Written, string? Confirmed, bool Sent, bool Unknown)
    {
        public static DirectoryWriteResult NotSent(string error) => new(error, null, null, Sent: false, Unknown: false);

        /// <summary>The operator's permission, asked immediately before the write, refused it: nothing was sent.</summary>
        public WriteRefusal? Withheld { get; init; }

        public static DirectoryWriteResult WithheldBy(WriteRefusal refusal) => NotSent(WithheldBecause(refusal)) with { Withheld = refusal };
    }

    /// <summary>What a conference room write is called where its permission is asked and logged.</summary>
    internal const string RoomWrite = "a conference room write";

    /// <summary>
    /// The re-check of the operator's permission for a write of an operation that may already have written: null when the
    /// page handed none over (the queued job, whose rows are authorised by the job runner), otherwise asked on the thread
    /// that issues each write, immediately before it (<see cref="ExchangeServiceBase.RefusalAtTheCommand"/>).
    /// </summary>
    private CommandRecheck? RecheckOf(WriteAuthority? authority) =>
        authority is null ? null : new CommandRecheck(authority, _logger, RoomWrite);

    /// <summary>
    /// Why a write the operator's permission refused at its ask was not attempted, as a sentence an operation that may
    /// already have written says it: never "Nothing was written", which is the refusal's alone.
    /// </summary>
    internal static string WithheldBecause(WriteRefusal refusal) => $"Not attempted: {WhyWithheld(refusal)}";

    /// <summary>What refused a write at its ask, as a sentence: the check that could not be made, or the refusal.</summary>
    internal static string WhyWithheld(WriteRefusal refusal) => refusal.CouldNotBeMade
        ? AuthorizationRecheck.Unreadable
        : $"the re-check of your permission refused it ({refusal.Message.TrimEnd('.')}).";

    // The attribute write on the room's AD account, for both writes this module makes there: City/State/Country (Room
    // Finder) and the room type tag (Room Type). By the validated objectGUID, through the server its preflight proved,
    // and decided by reading readBack back from that server - never by what Set-ADUser reported.
    private async Task<DirectoryWriteResult> WriteDirectoryAttributesAsync(ValidatedMailbox room, string roomEmail, Dictionary<string, object> attrs, IReadOnlyList<string> readBackNames, DirectoryWriteWords words, string purpose, string noDirectoryObject, string? server, ConferenceRoomDirectorySession directory,
        CommandRecheck? recheck = null)
    {
        if (room.DirectoryObjectGuid is not { } objectGuid)
            return DirectoryWriteResult.NotSent(noDirectoryObject);

        // aud-a2v. As the preflight's, in this write's words - after Set-Place, inside the row's partial. Sweep item 28: in a row
        // this is the row's one lookup, already answered by the preflight's, which refused the row had it returned none - so
        // a row does not reach this refusal. Kept so that a session whose first lookup this is still refuses.
        var lookup = await directory.LookupAsync(() => LookupDirectoryCredentialAsync(purpose, CancellationToken.None)); // sweep item 28: the row's one lookup
        // kd-59: after Set-Place - no cancel here, or the room is left half-configured
        var creds = lookup.Credentials;
        if (creds is null)
        {
            var refusal = $"{DirectoryCredentialRefusal(lookup)}. {words.Start} could not be written.";
            _logger.LogWarning("Set-ADUser {What} write for {Room} refused before its write: no AD credential was returned for {Purpose}: {Refusal}", words.Log, roomEmail, purpose, refusal);
            return DirectoryWriteResult.NotSent(refusal);
        }

        var serverName = DirectoryServerSaid(server);
        return await Task.Run(() =>
        {
            // aud-a2q. The step under way, for the catch at the end. It used to log "Set-ADUser
            // synced-attribute write failed" and tell the row it had failed to write, whichever step had
            // failed - the runspace, the module, the credential, the read of the object. Only those, and
            // building the write, reach it now: the write and the read-back settle their own errors
            // below, each in its own words, so what reaches the catch has written nothing.
            var step = "opening the directory runspace";
            try
            {
                var ps = directory.Pipeline(OpenDirectoryRunspace); // sweep item 28: the row's one runspace, cleared for this step

                step = "importing the ActiveDirectory module";
                directory.EnsureImported(ActiveDirectoryModuleImport.Import); // sweep item 28: once per row

                step = "preparing the module's AD credential";
                var credential = directory.Credential(() => VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain));

                // aud-a2d's read of the object before writing, asked of the server the write goes to - the
                // one the preflight located and proved (aud-a2q) - so the read, the write and the read-back
                // have one controller's answer. This read's DN is not consulted, so the write
                // cannot move to a domain nothing proved. Its refusal is returned as it is (aud-a2r): this
                // comes after Set-Place, inside the row's partial, where "Nothing was written." would be false.
                // Logged so as well (aud-a2u): the line says this write was refused, not that nothing was written.
                step = "reading the AD object";
                var confirmError = ConfirmDirectoryObject(ps, objectGuid, roomEmail, credential, out _, server);
                if (confirmError != null)
                {
                    _logger.LogWarning("Set-ADUser {What} write for {Room} refused before its write: {Refusal}", words.Log, roomEmail, confirmError);
                    return DirectoryWriteResult.NotSent(confirmError);
                }

                step = "Set-ADUser";
                // Write by the validated objectGUID (immutable identity), never by a name.
                ps.AddCommand("Set-ADUser")
                  .AddParameter("Identity", objectGuid)
                  .AddParameter("Replace", new System.Collections.Hashtable(attrs))
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                // To the server the preflight read the object through (aud-a2q); none - the default domain
                // controller - only for its explicit fallback.
                if (server is not null)
                    ps.AddParameter("Server", server);

                // The operator's permission, asked again on this thread once the write is built, immediately before it is
                // sent: refused, nothing is sent.
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    ps.Commands.Clear();
                    return DirectoryWriteResult.WithheldBy(recheck!.Refusal!);
                }

                // aud-a2q, aud-a2n's rule on this write: every outcome is held for the read-back below, not
                // only a clean return. A Set-ADUser that committed and then threw - a timeout after the server
                // took it - came back partial with the values in place. The error is the one it throws: under
                // -ErrorAction Stop an error the cmdlet writes is thrown from Invoke and leaves no record in
                // the stream (aud-a2o, measured), so there is no HadErrors check - it could see only a record
                // another command left in this shared stream (psl-2).
                Exception? writeError = null;
                try
                {
                    ps.Invoke();
                }
                catch (Exception ex)
                {
                    writeError = ex;
                }
                finally
                {
                    // The read-back runs on this pipeline: the write must not stay queued before it - it would run
                    // again, piped into the read - nor leave a record the read's own error check would take for its own.
                    ps.Commands.Clear();
                    ps.Streams.Error.Clear();
                }

                // aud-a2p. Done is the attributes reading back as written, not the write raising no error: a
                // domain controller that dropped the values, or a constraint it did not report, raises none and
                // changes nothing (Known Failure Class 2; aud-a2l for the room list). Read by the objectGUID
                // written, from the server it was sent to - whatever the write reported (aud-a2q). A
                // difference, or a read that cannot be made, fails the step naming the attribute and the server,
                // and nothing is reported written (aud-a2g). No retry: the operator re-runs.
                string? readError;
                List<string> unconfirmed;
                try
                {
                    (readError, unconfirmed) = ReadBackSyncedAttributes(ps, objectGuid, attrs, readBackNames, server, credential);
                }
                catch (Exception ex)
                {
                    (readError, unconfirmed) = (ex.Message, []);
                }
                var readBack = string.Join(", ", readBackNames);
                // aud-a2q. The write raised an error. Read back as written, the row succeeds - the values it
                // asked for are in place - but no object is reported written (aud-a2g): after an error nothing
                // tells whether this row's write put them there or they were there already. The detail says
                // so, with the error's own text, on the step and in the audit (as attributesConfirmedPresent,
                // where the written object would have been named), as aud-a2n does for the membership. Not as
                // written, or unreadable, the row is the failure it was, in the write's own words ("Failed to
                // write ..."), followed by what the read-back found.
                if (writeError is not null)
                {
                    if (readError != null)
                    {
                        // Sent, its error unexplained and its effect unread: whether the values are there is not known.
                        _logger.LogError(writeError, "Set-ADUser {What} write failed for {Room} on {Object} through {Server}, and reading it back afterwards failed too: {ReadError}", words.Log, roomEmail, objectGuid, serverName, readError);
                        return new DirectoryWriteResult($"Failed to write {words.Mid} on the AD object: {Sentence(writeError.Message)} Reading {readBack} back from {serverName} afterwards failed too: {readError}", null, null, Sent: true, Unknown: true);
                    }
                    if (unconfirmed.Count > 0)
                    {
                        var found = string.Join("; ", unconfirmed);
                        _logger.LogError(writeError, "Set-ADUser {What} write failed for {Room} on {Object} through {Server}; read back afterwards: {Detail}", words.Log, roomEmail, objectGuid, serverName, found);
                        return new DirectoryWriteResult($"Failed to write {words.Mid} on the AD object: {Sentence(writeError.Message)} Read back from {serverName} afterwards, {found}.", null, null, Sent: true, Unknown: false);
                    }
                    var confirmed = $"{words.Start}{ConfirmedInPlaceAfterWriteError} ({writeError.Message}): the AD object {objectGuid}, read back from {serverName}, holds {words.Them} as written. No directory object is recorded as written: whether this row's write put {words.Them} there is not known.";
                    _logger.LogWarning("Set-ADUser {What} write for {Room} on {Object}: {Confirmed}", words.Log, roomEmail, objectGuid, confirmed);
                    return new DirectoryWriteResult(null, null, confirmed, Sent: true, Unknown: false);
                }
                if (readError != null)
                {
                    // Sent and accepted, its effect unread: not known, and never told as written.
                    _logger.LogWarning("Set-ADUser {What} write for {Room} on {Object} could not be confirmed from {Server}: {Error}", words.Log, roomEmail, objectGuid, serverName, readError);
                    return new DirectoryWriteResult($"Set-ADUser on the AD object {objectGuid} for {roomEmail} could not be confirmed: reading {readBack} back from {serverName} failed: {readError}", null, null, Sent: true, Unknown: true);
                }
                if (unconfirmed.Count > 0)
                {
                    var detail = string.Join("; ", unconfirmed);
                    _logger.LogWarning("Set-ADUser {What} write for {Room} on {Object} not confirmed from {Server}: {Detail}", words.Log, roomEmail, objectGuid, serverName, detail);
                    return new DirectoryWriteResult($"Set-ADUser on the AD object {objectGuid} for {roomEmail} was not confirmed: read back from {serverName}, {detail}.", null, null, Sent: true, Unknown: false);
                }

                return new DirectoryWriteResult(null, objectGuid, null, Sent: true, Unknown: false);
            }
            catch (Exception ex)
            {
                // Only the steps before the write's Invoke get here (see step), so nothing was written.
                _logger.LogError(ex, "{What} for {Room} {Were} not written on the AD object {Object}: {Step} failed", words.Start, roomEmail, words.Were, objectGuid, step);
                return DirectoryWriteResult.NotSent($"{words.Start} {words.Were} not written on the AD object {objectGuid}: {step} failed: {ex.Message}");
            }
        });
    }

    // Whether the room can be added to its room list, settled before any write. A list
    // that does not exist yet is created cloud-side and a cloud list takes the cloud add, so neither
    // needs anything further. A list synchronized from on-premises takes the room only on-prem
    // (AddToRoomListViaAdAsync below), so everything that add needs and can be checked without
    // writing - a proven AD object, the AD credential, that object readable by its objectGUID,
    // exactly one on-prem group in the whole forest carrying the list's address, a writable domain
    // controller of that group's domain, and whether the room is already in it, read on that controller -
    // is checked here, and its absence refuses the row while nothing has been written. A list whose sync
    // state Exchange did not report is refused too: whether the row can complete is then unknown.
    // Returns the refusal, or null. (A genuine failure of the membership write after a passing
    // preflight - missing write-members delegation, say - remains the inherent two-system residual.)
    // roomPrimary is the address Exchange returned for the validated room: the membership test's key.
    private async Task<string?> PreflightRoomListAsync(ValidatedMailbox room, string roomPrimary, string roomEmail, RoomListTarget list, ConferenceRoomDirectorySession directory, CancellationToken cancellationToken)
    {
        if (!list.Exists)
            return null;

        // Every call on an existing list after this read names it by its Guid, cloud list or synced,
        // so a list Exchange reported without one cannot be added to. Refused here, while nothing has been
        // written, rather than at the add; and never by the name instead.
        if (list.Guid is null)
        {
            var refusal = $"Exchange reported no GUID for room list '{list.Name}', so the list cannot be named by an immutable identity, and the room is not added to it by its name. Check the list in Exchange Online.";
            // Logged where it is decided, as every refusal on these paths. In the room-list preflight's words, not the
            // on-prem one's: this and the next refuse an existing list of either kind, before its sync state is known.
            // Each is built without its " Nothing was written.", so the line carries the refusal as the others do.
            _logger.LogWarning("Room-list preflight for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, list.Name, refusal);
            return $"{refusal} Nothing was written.";
        }

        if (list.IsDirSynced is null)
        {
            var refusal = $"Exchange did not report whether room list '{list.Name}' is synchronized from on-premises, so it cannot be established before writing that the room can be added to it.";
            _logger.LogWarning("Room-list preflight for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, list.Name, refusal);
            return $"{refusal} Nothing was written.";
        }

        if (!list.TakesOnPremFallback)
            return null;

        // Already on the list, the add writes nothing - it finds the room among the members, by the
        // same test - so nothing on-prem is needed or asked for. Without this, a synced room re-run on
        // its synced list was refused whenever Active Directory could not be proven: a row that, before
        // this preflight existed, completed without touching the list at all.
        if (await IsOnRoomListAsync(list.Guid, roomPrimary, cancellationToken)) // before Set-Place, so it takes the cancel
            return null;

        if (room.DirectoryObjectGuid is not { } roomGuid)
        {
            var refusal = NoDirectoryObject(roomEmail, $"it cannot be added to room list '{list.Name}', which is synchronized from on-premises and takes members only there");
            _logger.LogWarning("On-prem room-list preflight for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, list.Name, refusal);
            return $"{refusal} Nothing was written.";
        }

        // As the City/State/Country preflight's: the line names the room, the list and the purpose asked with. The refusal
        // is built without its " Nothing was written.", as the three above, and its opening clause says why the lookup
        // returned none, as the City/State/Country preflight's.
        var purpose = $"on-prem room-list membership preflight for {roomEmail}";
        // A lookup that throws is refused as the City/State/Country preflight refuses it: a credential that could not be read.
        ModuleCredentialLookup lookup;
        try
        {
            lookup = await directory.LookupAsync(() => LookupDirectoryCredentialAsync(purpose, cancellationToken)); // the row's one lookup
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) // before Set-Place, as the City/State/Country preflight's
        {
            var refusal = $"{DirectoryCredentialLookupFailed}, and room list '{list.Name}' is synchronized from on-premises, so the room cannot be added to it.";
            _logger.LogWarning(ex, "On-prem room-list preflight for {Room} on {List} refused the row; nothing was written: the AD credential lookup for {Purpose} failed: {Refusal}", roomEmail, list.Name, purpose, refusal);
            return $"{refusal} Nothing was written.";
        }
        var creds = lookup.Credentials;
        if (creds is null)
        {
            var refusal = $"{DirectoryCredentialRefusal(lookup)}, and room list '{list.Name}' is synchronized from on-premises, so the room cannot be added to it.";
            _logger.LogWarning("On-prem room-list preflight for {Room} on {List} refused the row; nothing was written: no AD credential was returned for {Purpose}: {Refusal}", roomEmail, list.Name, purpose, refusal);
            return $"{refusal} Nothing was written.";
        }

        return await Task.Run(() =>
        {
            // The step under way, for the catch at the end, as the City/State/Country paths keep it, so a throw names the
            // step it came from. The resolver names its own three steps (ResolveAdGroupGuid). Every step here runs before
            // Set-Place, so the catch says nothing was written.
            var step = "opening the directory runspace";
            try
            {
                cancellationToken.ThrowIfCancellationRequested(); // a look before each directory step
                var ps = directory.Pipeline(OpenDirectoryRunspace); // the row's one runspace, cleared for this step

                step = "importing the ActiveDirectory module";
                cancellationToken.ThrowIfCancellationRequested(); // a look before each directory step
                directory.EnsureImported(ActiveDirectoryModuleImport.Import); // once per row

                step = "preparing the module's AD credential";
                var credential = directory.Credential(() => VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain));

                // The two objects the on-prem add names - the room's proven object and the list's
                // group - each read here exactly as the add will read them, without writing.
                step = "reading the room's AD object";
                cancellationToken.ThrowIfCancellationRequested(); // a look before each directory step
                var roomError = FindDirectoryObject(ps, roomGuid, roomEmail, credential, out var roomDn, out _);
                // Before any write: the refusal says so, as the resolver's and the membership read's below do, and is
                // logged, as theirs are.
                if (roomError != null)
                {
                    _logger.LogWarning("On-prem room-list preflight for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, list.Name, roomError);
                    return $"{Sentence(roomError)} Nothing was written.";
                }

                // The resolver's refusals are shared with the add, which meets them after the writes,
                // so here, as for the membership read below, the preflight says nothing was written.
                cancellationToken.ThrowIfCancellationRequested(); // a look before each directory step
                var (groupError, groupGuid, groupDn) = ResolveAdGroupGuid(ps, list.Name, list.PrimarySmtpAddress, credential, ref step);
                if (groupError != null)
                {
                    // A refusal the resolver returns is logged here, where it refuses the row, once, at Warning: the
                    // resolver is a static reader shared with the add, and only this path knows that nothing was written
                    // yet. Not again by the row, which puts the refusal on its result.
                    _logger.LogWarning("On-prem room-list preflight for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, list.Name, groupError);
                    return $"{groupError} Nothing was written.";
                }

                // The one writable controller of the group's domain the add will read, write and read back on, located
                // here while nothing is written: a domain's name lets each call reach a different controller, which may not
                // yet hold the room's account or the add. None located refuses the row now rather than after the writes.
                step = "locating a writable domain controller of the list's group's domain";
                cancellationToken.ThrowIfCancellationRequested(); // a look before each directory step
                var (controller, notLocated) = GroupManagementService.LocateWritableControllerOf(ps, groupDn);
                if (controller is null)
                {
                    var none = $"Room list '{list.Name}' is synchronized from on-premises, and {NoRoomListController(groupDn, notLocated)}, so the room cannot be added to it.";
                    _logger.LogWarning("On-prem room-list preflight for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, list.Name, none);
                    return $"{none} Nothing was written.";
                }

                // And whether the add will write at all: the room's membership of that group, read on that controller as
                // the add reads it. A membership that cannot be read refuses the row here, while nothing has been written.
                step = $"reading the membership of the list's group on domain controller {controller}";
                cancellationToken.ThrowIfCancellationRequested(); // a look before each directory step
                var (memberError, _) = ReadOnPremListMembership(ps, groupGuid, groupDn, roomDn, list.Name, credential, controller);
                if (memberError is null)
                {
                    // The group checked here is the group the add writes to after the writes, through this controller, or
                    // the add is not made.
                    directory.RoomListGroupGuid = groupGuid;
                    directory.RoomListController = (controller, GroupManagementService.ServerFromDn(groupDn)!);
                    return null;
                }
                // Logged as the resolver's refusal above. Not inside the membership read: it is also the add's read-back,
                // whose outcome the add logs with what the write reported, so a line there would log that outcome twice.
                var unread = ReadOnController(memberError, controller);
                _logger.LogWarning("On-prem room-list preflight for {Room} on {List} refused the row; nothing was written: {Refusal}", roomEmail, list.Name, unread);
                return $"{unread} Nothing was written.";
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) // the operator's cancel is no failed step
            {
                _logger.LogError(ex, "On-prem room-list preflight for {Room} on {List}: {Step} failed; nothing was written", roomEmail, list.Name, step);
                return $"Failed to validate the on-prem room list '{list.Name}' before writing: {step} failed: {Sentence(ex.Message)} Nothing was written.";
            }
        });
    }

    // Adds a room mailbox to an on-prem-mastered (DirSync'd) room-list group via the on-prem
    // AD object. Exchange Online refuses Add-DistributionGroupMember against a synced group
    // ("out of the current user's write scope ... being synchronized from your on-premises
    // organization"), so membership must be written on-prem and then syncs up - the
    // same shape as the Set-ADUser City/State/Country handling. Returns (null, the room's
    // objectGUID, null) once the membership write is confirmed - the room's DN read back on the
    // group's member attribute after it - (null, null, null) for the already-a-member
    // no-op - nothing was written - (null, null, a detail) when the write was refused or reported an
    // error and the read-back found the room all the same - a membership confirmed, not one this row
    // is known to have written - and (a failure message, null, null) otherwise.
    //
    // The member added is the AD object the room binder bound the room mailbox to, by objectGUID - not a
    // userPrincipalName match of the typed string. The group is found by listAddress, the primary SMTP address
    // Exchange reported for the list before any write - the address the preflight found it by. The membership read
    // before the write, the write and its read-back all go to one writable domain controller of the group's domain:
    // the one the row's preflight located, or one located here when no preflight did.
    // How an on-premises room-list add ended beyond its error: as the error says; not made, because the group the list's
    // address leads to is not the group the row's preflight checked, the group is no longer in the domain whose
    // controller the preflight located, or no writable controller of its domain could be located; or sent, with an
    // outcome that is not known.
    private enum OnPremListAddEnd { AsSaid, NotMade, NotKnown }

    private async Task<(string? error, string? written, string? confirmed, OnPremListAddEnd end)> AddToRoomListViaAdAsync(ValidatedMailbox room, string roomEmail, string roomListName, string? listAddress, ConferenceRoomDirectorySession directory,
        CommandRecheck? recheck = null)
    {
        if (room.DirectoryObjectGuid is not { } roomGuid)
        {
            var refusal = NoDirectoryObject(roomEmail, "the room could not be added to the on-prem room list");
            // Logged as the add's other refusals. Through the row only a race reaches it: the preflight passes a room with no
            // object on a synced list only when Exchange shows the room on the list already, and the add's own membership
            // read then no longer does.
            _logger.LogWarning("On-prem room-list add for {Room} on {List} refused before its write: {Refusal}", roomEmail, roomListName, refusal);
            return (refusal, null, null, OnPremListAddEnd.AsSaid);
        }

        // As the preflight's, in the add's words - after Set-Place, inside the row's partial. In a row this is the row's one
        // lookup, so it is reached only when no earlier step asked - no City/State/Country, the preflight asking for none
        // (the room on the list in Exchange then) and the cloud add no longer finding it there - or when the add is called
        // outside a row, with a session of its own.
        var purpose = $"on-prem room-list membership add for {roomEmail}";
        var lookup = await directory.LookupAsync(() => LookupDirectoryCredentialAsync(purpose, CancellationToken.None)); // the row's one lookup
        // After Set-Place, as the City/State/Country write's.
        var creds = lookup.Credentials;
        if (creds is null)
        {
            var refusal = $"{DirectoryCredentialRefusal(lookup)}. The room could not be added to the on-prem room list.";
            _logger.LogWarning("On-prem room-list add for {Room} on {List} refused before its write: no AD credential was returned for {Purpose}: {Refusal}", roomEmail, roomListName, purpose, refusal);
            return (refusal, null, null, OnPremListAddEnd.AsSaid);
        }

        return await Task.Run<(string? error, string? written, string? confirmed, OnPremListAddEnd end)>(() =>
        {
            // The step under way, as in the preflight above, so the catch at the end names the step that threw. The write and
            // the read-back settle their own errors below, each in its own words, so only the steps before the write's Invoke
            // reach the catch: whatever reaches it, this row did not add the room.
            var step = "opening the directory runspace";
            try
            {
                var ps = directory.Pipeline(OpenDirectoryRunspace); // the row's one runspace, cleared for this step

                step = "importing the ActiveDirectory module";
                directory.EnsureImported(ActiveDirectoryModuleImport.Import); // once per row

                step = "preparing the module's AD credential";
                var credential = directory.Credential(() => VaultCredential.ToPSCredential(creds.Value.username, creds.Value.password, creds.Value.domain));

                // BOTH objects by immutable GUID, fail-closed, before any write - so the wrong
                // member is never added to the wrong group. The room's is the validated one.
                step = "reading the room's AD object";
                var roomError = FindDirectoryObject(ps, roomGuid, roomEmail, credential, out var roomDn, out _);
                // After Set-Place and the timezone, inside the row's partial: the refusal is returned as it is, with no
                // "Nothing was written.", and logged as the resolver's below.
                if (roomError != null)
                {
                    _logger.LogWarning("On-prem room-list add for {Room} on {List} refused before its write: {Refusal}", roomEmail, roomListName, roomError);
                    return (roomError, null, null, OnPremListAddEnd.AsSaid);
                }

                var (groupError, groupGuid, groupDn) = ResolveAdGroupGuid(ps, roomListName, listAddress, credential, ref step);
                if (groupError != null)
                {
                    // Logged where the add refuses, once, as in the preflight above. This is after Set-Place, inside the
                    // row's partial, so the line says the add's write was not made, not that nothing was.
                    _logger.LogWarning("On-prem room-list add for {Room} on {List} refused before its write: {Refusal}", roomEmail, roomListName, groupError);
                    // A group the preflight checked that can no longer be found by the list's address and read as itself.
                    return (groupError, null, null, directory.RoomListGroupGuid is null ? OnPremListAddEnd.AsSaid : OnPremListAddEnd.NotMade);
                }

                // The group the list's address leads to now must be the group the row's preflight checked before any
                // write: the address can have moved to another group since, and that group was never checked.
                if (directory.RoomListGroupGuid is { } bound && !string.Equals(bound, groupGuid, StringComparison.OrdinalIgnoreCase))
                {
                    var changed = $"the list's address '{listAddress}' now leads to on-premises group {groupDn} ({groupGuid}), not to the group checked before the writes ({bound}).";
                    _logger.LogWarning("On-prem room-list add for {Room} on {List} not made: {Changed}", roomEmail, roomListName, changed);
                    return (changed, null, null, OnPremListAddEnd.NotMade);
                }

                // One writable controller of the group's domain takes the membership read below, the write and its
                // read-back, so each is answered by the controller that took the others: a domain's name lets every call
                // reach a different one, which may not yet hold the room's account or the add. It is the controller the
                // row's preflight located and read the membership on before the writes; the add locates one itself only
                // when no preflight did - the room shown on the list in Exchange then, and not by the time of the add, or
                // the add called outside a row. A group no longer in the domain that controller was located for, or none
                // located: the add is not made, before anything is read on a controller or the operator's permission is
                // asked for the write.
                string controller;
                if (directory.RoomListController is { } handed)
                {
                    if (!string.Equals(handed.Domain, GroupManagementService.ServerFromDn(groupDn), StringComparison.OrdinalIgnoreCase))
                    {
                        var moved = $"its on-premises group {groupDn} is no longer in {handed.Domain}, the domain whose writable domain controller {handed.Controller} was located before the writes, so nothing was sent to add the room.";
                        _logger.LogWarning("On-prem room-list add for {Room} on {List} not made: {Refusal}", roomEmail, roomListName, moved);
                        return (moved, null, null, OnPremListAddEnd.NotMade);
                    }
                    controller = handed.Controller;
                }
                else
                {
                    var (located, notLocated) = GroupManagementService.LocateWritableControllerOf(ps, groupDn);
                    if (located is null)
                    {
                        var none = $"{NoRoomListController(groupDn, notLocated)}, so nothing was sent to add the room.";
                        _logger.LogWarning("On-prem room-list add for {Room} on {List} not made: {Refusal}", roomEmail, roomListName, none);
                        return (none, null, null, OnPremListAddEnd.NotMade);
                    }
                    controller = located;
                }
                _logger.LogInformation("On-prem room-list add for {Room} on {List}: through domain controller {Controller} to {Group}", roomEmail, roomListName, controller, groupDn);

                // Idempotency: skip the add if the room is already a member (matches the cloud
                // path's already-member no-op so a re-run is safe). Read from the group's member
                // attribute, as the preflight read it before anything was written - not by
                // Get-ADGroupMember. Read again here rather than carried across the writes: a stale
                // "already a member" would report success, silently, for a room taken off the group in
                // between; a fresh read adds it, or fails loudly.
                step = $"reading the membership of the list's group on domain controller {controller}";
                var (memberError, alreadyMember) = ReadOnPremListMembership(ps, groupGuid, groupDn, roomDn, roomListName, credential, controller);
                if (memberError != null)
                {
                    // As the resolver's refusal above. The same read as the read-back below, whose outcome is logged
                    // there, with the write's.
                    var unread = ReadOnController(memberError, controller);
                    _logger.LogWarning("On-prem room-list add for {Room} on {List} refused before its write: {Refusal}", roomEmail, roomListName, unread);
                    return (unread, null, null, OnPremListAddEnd.AsSaid);
                }
                if (alreadyMember)
                    return (null, null, null, OnPremListAddEnd.AsSaid);

                // The room goes on the group's own member attribute, written on the located controller of the group's
                // domain - the form both group modules write (GroupManagementService.BuildMemberAttributeWrite). Not
                // Add-ADGroupMember: with no -Server it cannot find a group outside the default domain, and routed to the
                // group's domain it resolves -Members there as well, where a room from another domain does not exist
                // ("Cannot find an object with identity ... under: ..."), so a group the forest search found in another
                // domain would fail after Set-Place. The group by the objectGUID its own domain answered with; the room
                // by the DN of its proven object, the DN the membership read above compared, never null here - that read
                // refuses a room read without one. Not by a name or a UPN.
                step = "Set-ADGroup on the group's member attribute";
                ps.AddCommand("Set-ADGroup")
                  .AddParameter("Identity", groupGuid)
                  .AddParameter("Add", GroupManagementService.BuildMemberAttributeWrite(roomDn!))
                  .AddParameter("Server", controller)
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                // Every outcome of the write is held for the read-back below: the row is decided by the group's member
                // attribute, never by what the write reported (Known Failure Class 2 - both group modules settle their
                // writes this way). A write the server took and then failed to answer for - a timeout after the commit -
                // is settled by the read-back; one refused or failing without effect is a failed row carrying its error.
                // The write's error is the one it throws, as GroupManagementService takes its two Set-ADGroup member
                // writes. Under -ErrorAction Stop an error the cmdlet writes is thrown from Invoke and leaves no record in
                // the stream; a HadErrors check would take any record an earlier command left in this shared stream -
                // HadErrors is true while any record remains - for this write's error. That makes -ErrorAction Stop
                // load-bearing: without it a refusal would be a record, cleared below unread, and a raced add reported as
                // written.
                //
                // The operator's permission, asked again on this thread once the write is built, immediately before it is
                // sent - after the credential, the room's and the group's reads and the membership read: refused, nothing
                // is sent, and the caller reads the refusal from the re-check.
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    ps.Commands.Clear();
                    return (WithheldBecause(recheck!.Refusal!), null, null, OnPremListAddEnd.AsSaid);
                }
                Exception? writeError = null;
                try
                {
                    ps.Invoke();
                }
                catch (Exception ex)
                {
                    writeError = ex;
                }
                finally
                {
                    // The read-back below runs on this pipeline: the write must not stay queued before it,
                    // nor its error be the one the read reports - a record left here would make the read's
                    // HadErrors true and fail a read that succeeded.
                    ps.Commands.Clear();
                    ps.Streams.Error.Clear();
                }
                // Whether the error is the refusal of a value already there now decides only how the outcome is
                // told - which detail a confirmed membership carries, how a failure is worded - never whether the
                // read-back runs or what it decides. Known by the error's code first, its text only without one.
                var refusedAsPresent = writeError is not null && IsValueAlreadyPresentRefusal(writeError);

                // The write is not taken as done because it raised no error - a domain controller that dropped
                // the value, or a constraint it did not report, raises none and changes nothing (Known Failure
                // Class 2). Done is the room's DN on the group's member attribute, read back with the read the
                // check above made (by the group's DN, the answer's objectGUID checked, compared by DN), on the
                // controller the write went to. Not there is a failure naming the group and that controller, and
                // the audit names nothing written; not readable is an outcome not known. No retry: the operator
                // re-runs, and a re-run finds the room already a member, or writes again.
                string? readError;
                bool present;
                try
                {
                    (readError, present) = ReadOnPremListMembership(ps, groupGuid, groupDn, roomDn, roomListName, credential, controller);
                }
                catch (Exception ex)
                {
                    // A read that threw - the domain controller unreachable, say - says nothing either way.
                    (readError, present) = (ex.Message, false);
                }
                if (readError != null)
                {
                    _logger.LogWarning("On-prem room-list add for {Room} on {List} could not be confirmed from {Server}: {Error} (the write reported: {WriteError})", roomEmail, roomListName, controller, readError, writeError?.Message ?? "no error");
                    return ($"Adding {roomEmail} to on-prem room list '{roomListName}' could not be confirmed: reading its group {groupDn} back from {controller} failed: {readError}"
                        + (writeError is null ? ""
                            : refusedAsPresent ? $" Before that, Active Directory refused the add as a value already there ({writeError.Message})."
                            : $" Before that, Set-ADGroup reported an error ({writeError.Message})."), null, null, OnPremListAddEnd.NotKnown);
                }
                if (!present)
                {
                    _logger.LogWarning("On-prem room-list add for {Room} on {List} not confirmed: {Group} read back from {Server} does not hold the room (the write reported: {WriteError})", roomEmail, roomListName, groupDn, controller, writeError?.Message ?? "no error");
                    return ($"Adding {roomEmail} to on-prem room list '{roomListName}' was not confirmed: its group {groupDn}, read back from {controller}, does not hold the room as a member"
                        + (writeError is null ? "."
                            : refusedAsPresent ? $", though Active Directory refused the add as a value already there ({writeError.Message})."
                            : $", and Set-ADGroup reported an error ({writeError.Message})."), null, null, OnPremListAddEnd.AsSaid);
                }
                // The room there and the write reported nothing: this row's write put it there.
                if (writeError is null)
                    return (null, roomGuid, null, OnPremListAddEnd.AsSaid);

                // Name only what a write produced. The room is there after a refused or failing write: the row
                // succeeds, the membership it asked for being in place, but no directory object is reported written. A
                // refusal says this row's write changed nothing - another actor's add got there first; after any other
                // error nothing can tell whether it did. The detail says which, with the error's own text, in the step
                // and in the audit (as membershipConfirmedPresent, where the written object would have been named).
                var confirmed = refusedAsPresent
                    ? $"{ConfirmedAfterRefusal} ({writeError.Message}): its group {groupDn}, read back from {controller}, holds the room. No directory object is recorded as written: this row's add did not put it there."
                    : $"{ConfirmedAfterWriteError} ({writeError.Message}): its group {groupDn}, read back from {controller}, holds the room. No directory object is recorded as written: whether this row's add put it there is not known.";
                _logger.LogWarning("On-prem room-list add for {Room} on {List}: {Confirmed}", roomEmail, roomListName, confirmed);
                return (null, null, confirmed, OnPremListAddEnd.AsSaid);
            }
            catch (Exception ex)
            {
                // Only the steps before the write's Invoke get here (see step), so the room was not added by this row. This
                // comes after Set-Place and the timezone, inside the row's partial, so it does not say nothing was written.
                _logger.LogError(ex, "On-prem room-list add for {Room} on {List}: {Step} failed", roomEmail, roomListName, step);
                return ($"Failed to add the room to the on-prem room list '{roomListName}': {step} failed: {ex.Message}", null, null, OnPremListAddEnd.AsSaid);
            }
        });
    }

    // Confirms the validated room's AD object can be read, by its objectGUID, before an AD write
    // (aud-a2d). Shared by the pre-mutation preflight and the writes, so they read the same object.
    // Returns an error message, or null when exactly that object answered. It replaced a lookup
    // of the typed string by userPrincipalName, which found whichever object held that UPN.
    // Assumes the ActiveDirectory module is already imported into the runspace.
    // aud-a2r. Its refusals say nothing of what was or was not written - the caller knows, as with
    // ResolveAdGroupGuid's. The two preflights, before any write, add "Nothing was written."; the
    // City/State/Country write and the room-list add, after Set-Place, add nothing, their refusal shown
    // inside the row's partial, which says what was written. It used to end every refusal so.
    // aud-a2u. Nor does it log them: each caller logs its refusal where it refuses (aud-a2t's placement) - only the caller
    // knows whether anything was written, which its line says - one line at each of the four for all three refusals, the
    // error record and the empty answer among them, which no stand-in produces.
    // It also reports the object's distinguished name as Active Directory returned it (null
    // when it returned none): the on-prem room-list membership is compared by it (aud-a2i). With a
    // server - the domain controller an attribute write's preflight located - the read is asked of it;
    // with none, of the module's default.
    private static string? ConfirmDirectoryObject(PowerShell ps, string objectGuid, string roomEmail, PSCredential credential, out string? distinguishedName, string? server = null)
    {
        distinguishedName = null;
        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", objectGuid)
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        if (server is not null)
            ps.AddParameter("Server", server);
        var found = ps.Invoke();
        if (ps.HadErrors)
            return FirstError(ps) ?? $"AD lookup of the validated object {objectGuid} for {roomEmail} failed.";
        ps.Commands.Clear();

        if (found.Count != 1)
            return $"The AD object validated for '{roomEmail}' ({objectGuid}) could not be read ({found.Count} found).";

        var readGuid = found[0].Properties["ObjectGUID"]?.Value?.ToString();
        if (!string.Equals(readGuid, objectGuid, StringComparison.OrdinalIgnoreCase))
            return $"Active Directory answered {objectGuid} with a different object ({readGuid ?? "no ObjectGUID"}).";

        distinguishedName = found[0].Properties["DistinguishedName"]?.Value?.ToString();
        return null;
    }

    // The validated room's AD object, found in whichever domain of the forest it lives in: no domain is the room's by
    // assumption (Architectural Invariant 7). It is read by its objectGUID with no server first - the module's default
    // domain, which answers for an object of its own, and for no other: a read with no server never leaves that domain,
    // and by itself would refuse a room account in another domain as not found. When that read answers that there is no
    // such object - and only then - the object is
    // read by the same objectGUID through the forest's global catalog, which holds every domain's objects and is
    // discovered from the forest itself, never named or configured; an objectGUID names one object forest-wide, so the
    // catalog can answer with that object or with none. Its distinguished name there names the domain it lives in,
    // which is where an attribute write is then routed and the object read again (PreflightDirectoryWriteAsync).
    // Returns ConfirmDirectoryObject's refusal for an object that answered wrongly, or null with the distinguished name
    // and whether the catalog found it. Throws, in both reads' words, when neither read finds it: the caller's catch
    // names the step, as it does for the one read this replaces.
    private static string? FindDirectoryObject(PowerShell ps, string objectGuid, string roomEmail, PSCredential credential, out string? distinguishedName, out bool throughCatalog)
    {
        throughCatalog = false;
        string notHere;
        try
        {
            return ConfirmDirectoryObject(ps, objectGuid, roomEmail, credential, out distinguishedName);
        }
        catch (Exception ex) when (IsNotFound(ex, objectGuid))
        {
            // Only the directory's own answer that the default domain holds no such object sends the read on to the
            // forest's catalog (IsNotFound, the piece the app's other directory reads tell a confirmed absence by). Any
            // other failure of this read - a controller that did not answer, a credential it refused - is the read's
            // failure and is thrown to the caller as it is: it says nothing about where the object lives.
            // The read's command stays queued when it throws, and its record in the stream: neither is the next read's.
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            notHere = ex.Message;
        }

        var (catalog, catalogError) = ResolveForestGlobalCatalog(ps, credential);
        ps.Streams.Error.Clear();
        if (catalog is null)
            throw new InvalidOperationException($"{Sentence(notHere)} It could not be looked for in the forest's other domains: the forest's global catalog could not be resolved ({catalogError}).");

        try
        {
            var error = ConfirmDirectoryObject(ps, objectGuid, roomEmail, credential, out distinguishedName, catalog);
            throughCatalog = error is null;
            return error;
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
            throw new InvalidOperationException($"{Sentence(notHere)} Looked for in the forest's other domains through the global catalog {catalog}, it could not be read there either: {Sentence(ex.Message)}", ex);
        }
    }

    // aud-a2q. The validated object read by its objectGUID through server - the route the City/State/Country write and
    // its read-back take - for the preflight. In the shape of this file's other reads: an error record fails it, and
    // exactly one object, the one asked for, must answer. Returns why not, or null; a throw is the caller's to catch,
    // and the caller reports the reason in a refusal naming the server.
    private static string? ReadObjectThrough(PowerShell ps, string objectGuid, string server, PSCredential credential)
    {
        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", objectGuid)
          .AddParameter("Server", server)
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        var found = ps.Invoke();
        if (ps.HadErrors)
            return FirstError(ps) ?? $"Get-ADUser reported an error reading {objectGuid}.";
        ps.Commands.Clear();

        var answered = found.Count == 1 ? found[0]?.Properties["ObjectGUID"]?.Value?.ToString() : null;
        return answered is not null && string.Equals(answered, objectGuid, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{found.Count} object(s) answered, ObjectGUID {answered ?? "none"}";
    }

    // Why a located domain controller cannot take the write, as the end of a sentence that names it, or null when it can:
    // the validated object must answer through it by its objectGUID (ReadObjectThrough), and its own RootDSE, read through
    // it with the module's credential, must not carry the read-only domain controller capability. The locator was asked
    // for a writable controller; its word alone is not taken for it, because a read-only controller answers every read
    // and refuses every write - the check AD Attribute Editor makes before it pins a controller
    // (ADAttributeEditorService.PinDomainController). A RootDSE that cannot be read confirms nothing, so it fails the
    // controller too. Never throws.
    private static string? DomainControllerProblem(PowerShell ps, string objectGuid, string server, PSCredential credential)
    {
        string? routeError;
        try
        {
            routeError = ReadObjectThrough(ps, objectGuid, server, credential);
        }
        catch (Exception ex)
        {
            routeError = ResolveFailure(ex).primary; // the cmdlet's own words, not the wrapper -ErrorAction Stop puts on them
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }
        if (routeError != null)
            return $"could not be read there: {Sentence(routeError)}";

        try
        {
            ps.AddCommand("Get-ADRootDSE")
              .AddParameter("Server", server)
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var root = ps.Invoke();
            if (ps.HadErrors)
                return $"is not confirmed writable: its RootDSE could not be read: {Sentence(FirstError(ps) ?? "Get-ADRootDSE reported an error")}";
            if (root.Count != 1 || root[0] is null)
                return $"is not confirmed writable: reading its RootDSE answered {root.Count} object(s).";
            return IsReadOnlyDomainController(root[0])
                ? "reports itself a read-only domain controller, which takes no write."
                : null;
        }
        catch (Exception ex)
        {
            return $"is not confirmed writable: its RootDSE could not be read: {Sentence(ResolveFailure(ex).primary)}";
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }
    }

    // Whether a RootDSE is a read-only domain controller's: its supportedCapabilities carries the capability AD Attribute
    // Editor reads for the same purpose (ADAttributeEditorService.ReadOnlyDcCapability), as one string or a collection.
    private static bool IsReadOnlyDomainController(PSObject rootDse)
    {
        IEnumerable<string?> capabilities = Unwrapped(rootDse.Properties["supportedCapabilities"]?.Value) switch
        {
            null => [],
            string single => [single],
            System.Collections.IEnumerable many => many.Cast<object?>().Select(v => Unwrapped(v)?.ToString()),
            var other => [other.ToString()],
        };
        return capabilities.Any(capability => string.Equals(capability?.Trim(), ADAttributeEditorService.ReadOnlyDcCapability, StringComparison.Ordinal));
    }

    // The server an attribute write on the room's AD account was sent to and read back from, as a result names it: the
    // domain controller its preflight located, or - for an object whose distinguished name names no domain - the default.
    private static string DirectoryServerSaid(string? server) => server ?? "the default domain controller";

    // One writable domain controller of domain that runs the AD web services, as the DC locator names it now - discovered
    // at run time from the domain the object's own distinguished name names, never named or configured (Architectural
    // Invariant 7). Writable, because a read-only controller answers reads and refuses every write; the web services,
    // because that is what these cmdlets speak to. Returns the host, or null and why; it never throws. In the fail-closed
    // shape this file's global-catalog discovery has: the caller refuses on none, and no other server stands in.
    // afresh asks the locator to discover again rather than answer from what it remembers (-ForceDiscover): for the one
    // replacement of a controller that was located and cannot be used.
    private static (string? host, string? error) LocateDomainController(PowerShell ps, string domain, bool afresh = false)
    {
        try
        {
            ps.AddCommand("Get-ADDomainController")
              .AddParameter("Discover")
              .AddParameter("Writable")
              .AddParameter("Service", "ADWS")
              .AddParameter("DomainName", domain)
              .AddParameter("ErrorAction", "Stop");
            if (afresh)
                ps.AddParameter("ForceDiscover");
            var found = ps.Invoke();
            if (ps.HadErrors)
                return (null, FirstError(ps) ?? "Get-ADDomainController reported an error");
            // The module may answer the host as one string or as a collection holding it: the first one named.
            var host = (found.Count > 0 ? Unwrapped(found[0]?.Properties["HostName"]?.Value) : null) switch
            {
                string single => single,
                System.Collections.IEnumerable many => many.Cast<object?>().Select(v => Unwrapped(v)?.ToString()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)),
                var other => other?.ToString(),
            };
            return string.IsNullOrWhiteSpace(host) ? (null, "the locator named no domain controller") : (host.Trim(), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }
    }

    // aud-a2p. The attributes the City/State/Country write is confirmed by: City, State and Country as the operator
    // gave them. c and countryCode go in the same -Replace as co and are not read - *assumption, not probed*: one
    // -Replace is one LDAP modify, applied whole, so co read back as written says the request applied.
    private static readonly string[] SyncedAttributesReadBack = ["l", "st", "co"];

    // aud-a2p. The attributes Set-ADUser wrote, read back by the objectGUID written, from the server the write was
    // sent to (null: the module's default, as the write's). In the shape of this file's other reads: an error record
    // fails it - after a read, whatever left one, the answer is not known good, and failing is the safe direction -
    // and exactly one object, the one written, must answer: another object's attributes confirm nothing. Returns the
    // read's error, or what did not read back as written (empty when everything did).
    private static (string? error, List<string> unconfirmed) ReadBackSyncedAttributes(
        PowerShell ps, string objectGuid, IReadOnlyDictionary<string, object> written, IReadOnlyList<string> readBackNames, string? server, PSCredential credential)
    {
        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", objectGuid)
          .AddParameter("Properties", readBackNames.ToArray())
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        if (server is not null)
            ps.AddParameter("Server", server);
        var found = ps.Invoke();
        if (ps.HadErrors)
            return (FirstError(ps) ?? $"Get-ADUser reported an error reading {objectGuid}.", []);
        ps.Commands.Clear();

        var answered = found.Count == 1 ? found[0]?.Properties["ObjectGUID"]?.Value?.ToString() : null;
        if (answered is null || !string.Equals(answered, objectGuid, StringComparison.OrdinalIgnoreCase))
            return ($"{found.Count} object(s) answered, ObjectGUID {answered ?? "none"}", []);

        return (null, UnconfirmedSyncedAttributes(written, found[0], readBackNames));
    }

    // aud-a2p. What the write put in its -Replace that the object read back does not hold, one description each. Only
    // what this row wrote: an attribute it left blank is not written, so whatever the object holds there is not this
    // write's to confirm. The write's own values - BuildSyncedUserAttributes's, trimmed as it trims - against the value
    // as read, nothing trimmed, compared ordinal: stricter than the directory's own matching, and a difference only
    // ever fails the row, never passes it. An empty value and an absent attribute are the same, the directory keeping
    // no empty value. Pure, for unit testing.
    internal static List<string> UnconfirmedSyncedAttributes(IReadOnlyDictionary<string, object> written, PSObject read, IReadOnlyList<string>? readBackNames = null)
    {
        var unconfirmed = new List<string>();
        foreach (var name in readBackNames ?? SyncedAttributesReadBack)
        {
            if (!written.TryGetValue(name, out var value))
                continue;
            var expected = EmptyAsAbsent(value?.ToString());
            var actual = EmptyAsAbsent(ReadDirectoryString(read, name));
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
                unconfirmed.Add($"{name} ({SyncedAttributeLabel(name)}) {(actual is null ? "is not set" : $"is '{actual}'")}, not {(expected is null ? "empty" : $"'{expected}'")} as written");
        }
        return unconfirmed;
    }

    private static string SyncedAttributeLabel(string name) => name switch
    {
        "l" => "City",
        "st" => "State",
        "co" => "Country",
        RoomTypeAttribute => "Room type",
        _ => name,
    };

    private static string? EmptyAsAbsent(string? value) => string.IsNullOrEmpty(value) ? null : value;

    // The text ended as a sentence, so another can follow it in one message.
    private static string Sentence(string text)
    {
        var trimmed = text.TrimEnd();
        return trimmed.EndsWith('.') ? trimmed : trimmed + ".";
    }

    // A single-valued attribute as read, null when absent. *Assumption, not probed*: the module answers one with its
    // value, as ADAttributeEditorService reads its attributes (Properties[..].Value). A collection is taken as its one
    // element, so a collection-shaped answer is not told as a difference; several values are not the one written.
    private static string? ReadDirectoryString(PSObject read, string name)
    {
        var value = Unwrapped(read.Properties[name]?.Value);
        if (value is null or string)
            return (string?)value;
        if (value is System.Collections.IEnumerable values)
        {
            var items = values.Cast<object?>().Select(v => Unwrapped(v)?.ToString()).ToList();
            return items.Count switch
            {
                0 => null,
                1 => items[0],
                _ => string.Join("; ", items),
            };
        }
        return value.ToString();
    }

    private static object? Unwrapped(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;

    // Resolve a room list (distribution group) to exactly one immutable on-prem ObjectGUID, and
    // refuse on not-found or ambiguous - same fail-closed posture as ConfirmDirectoryObject so an
    // on-prem membership write can never target the wrong group. Shared by the room-list preflight
    // and the add (aud-a2f), so they resolve the same group. Also reports the group's DN, by which
    // its membership is read (aud-a2i). Assumes the ActiveDirectory module is already imported.
    //
    // Found by the list's address and nothing else: the one group whose mail is the primary SMTP
    // address Exchange holds for the list (listAddress, read with its sync state before any write).
    // A group that only shares the list's name is not the list's group: names are not identities,
    // and Exchange exposes no immutable attribute tying a synced group to its on-prem object, so the
    // address is the binding. It is a value in an LDAP filter, escaped, so it is matched as it stands
    // whatever characters it holds. When the search finds no group or several, the refusal names the
    // list and the address searched, and what to put right; it does not offer a likely-looking group
    // to choose: the data is the operator's to correct, not the app's to guess at.
    //
    // Searched in the forest's global catalog, not in one domain. Without -Server, Get-ADGroup is
    // answered by a domain controller of the domain the cmdlet binds to by default and sees only
    // that domain's groups, so a list synced from a group in any other domain would not be found.
    // The catalog widens what can match, and the exactly-one rule holds across all of it: an address
    // that a group in each of two domains carries refuses. No catalog refuses too, before any write -
    // never a fallback to one domain. The one match is re-read in its own domain
    // (ReadAdGroupInItsDomain), and that read's objectGUID and DN are what the membership read and
    // the write use, so the preflight and the add resolve the same object the same way.
    //
    // Its three steps - the catalog, the search, the re-read - are one call to the preflight and the
    // add, so it names each in the caller's step, by ref, before running it: a throw from the search
    // or the re-read reaches the caller's catch, which names the step under way. The catalog's
    // failure never throws - ResolveForestGlobalCatalog catches it - and is refused here in words
    // naming it.
    //
    // It logs nothing: each caller logs a refusal it returns where that refuses the row, once.
    private static (string? error, string? objectGuid, string? distinguishedName) ResolveAdGroupGuid(PowerShell ps, string roomListName, string? listAddress, PSCredential credential, ref string step)
    {
        // A list Exchange reports no address for has nothing to find its group by. Refused before the
        // forest is asked anything: a search for an empty mail is not a search for this list's group,
        // whatever the directory makes of it.
        var address = listAddress?.Trim() ?? "";
        if (address.Length == 0)
            return ($"Exchange reported no primary SMTP address for room list '{roomListName}', so its on-prem group cannot be identified: the group is found by that address alone, never by its name. Check the list in Exchange Online. The room was not added to the list.", null, null);

        step = "resolving the forest's global catalog";
        var (catalog, catalogError) = ResolveForestGlobalCatalog(ps, credential);
        if (catalog is null)
            return ($"The forest's global catalog could not be resolved ({catalogError}), so the on-prem group for room list '{roomListName}' cannot be looked up across the forest. Refusing rather than searching one domain.", null, null);

        step = "searching the forest's global catalog for the list's group";
        var escaped = ProtectedPrincipalService.EscapeLdapFilter(address);
        ps.AddCommand("Get-ADGroup")
          .AddParameter("LDAPFilter", $"(mail={escaped})")
          .AddParameter("Server", catalog)
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        var found = ps.Invoke();
        if (ps.HadErrors)
            return (FirstError(ps) ?? $"AD lookup failed for room list '{roomListName}'.", null, null);
        ps.Commands.Clear();

        if (found.Count == 0)
            return ($"No on-prem AD group in the forest has mail '{address}', the primary SMTP address Exchange holds for room list '{roomListName}'. Check that the list's group in on-premises Active Directory carries exactly that address in its mail attribute. The room was not added to the list.", null, null);
        if (found.Count > 1)
            return ($"Multiple on-prem AD groups ({found.Count}) in the forest have mail '{address}', the primary SMTP address Exchange holds for room list '{roomListName}'. Check which of them is the list's group; only it may carry that address. Refusing to write to avoid the wrong group.", null, null);

        var objectGuid = found[0].Properties["ObjectGUID"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(objectGuid))
            return ($"Resolved on-prem AD group for room list '{roomListName}' has no ObjectGUID; refusing to write.", null, null);

        step = "reading the list's group in its own domain";
        return ReadAdGroupInItsDomain(ps, roomListName, objectGuid, found[0].Properties["DistinguishedName"]?.Value?.ToString(), address, credential);
    }

    // aud-a2j. The group the catalog search found, read again by its DN on a domain controller of
    // the domain that DN names - the domain that holds the group, where its membership is read and
    // the write goes. A global catalog holds a partial, read-only copy of every domain and can lag
    // behind it: the group must be there under that DN as the same object (objectGUID), or the row
    // is refused rather than written to a group the catalog remembered. A DN that names no domain
    // cannot be routed, and refuses. GroupManagementService.ResolveMemberForWrite makes the same
    // re-read for the same reason. Assumes the ActiveDirectory module is already imported.
    //
    // aud-a2z. listAddress is the list's address the catalog search matched the group by (aud-a2k): the re-read confirms
    // the group still carries it, below.
    private static (string? error, string? objectGuid, string? distinguishedName) ReadAdGroupInItsDomain(
        PowerShell ps, string roomListName, string objectGuid, string? distinguishedName, string listAddress, PSCredential credential)
    {
        var server = GroupManagementService.ServerFromDn(distinguishedName);
        if (server is null)
            return ($"The on-prem AD group found for room list '{roomListName}' has no distinguished name that names its domain ({distinguishedName ?? "none"}); refusing to write.", null, null);

        ps.AddCommand("Get-ADGroup")
          .AddParameter("Identity", distinguishedName)
          .AddParameter("Properties", new[] { "mail" })
          .AddParameter("Server", server)
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        var read = ps.Invoke();
        if (ps.HadErrors)
            return (FirstError(ps) ?? $"The on-prem AD group for room list '{roomListName}' could not be read in its own domain ({server}).", null, null);
        ps.Commands.Clear();

        var readGuid = read.Count == 1 ? read[0]?.Properties["ObjectGUID"]?.Value?.ToString() : null;
        var readDn = read.Count == 1 ? read[0]?.Properties["DistinguishedName"]?.Value?.ToString() : null;
        if (readGuid is null || !string.Equals(readGuid, objectGuid, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(readDn))
            return ($"The on-prem AD group the forest's global catalog found for room list '{roomListName}' ({objectGuid}) is not what its own domain ({server}) holds at that name: {read.Count} object(s) answered, ObjectGUID {readGuid ?? "none"}. Refusing to write.", null, null);

        // aud-a2z. And the group still carries the list's address in its own domain. The catalog found it by that mail, and
        // a catalog behind an address move answers the group the address has left: its objectGUID and DN still check out,
        // and the room would be added to a group that is no longer the list's. Compared as an address is, trimmed and
        // ignoring case; another address, or none, refuses.
        var readMail = read[0]!.Properties["mail"]?.Value?.ToString()?.Trim();
        if (!string.Equals(readMail, listAddress, StringComparison.OrdinalIgnoreCase))
            return ($"The on-prem AD group the forest's global catalog found for room list '{roomListName}' ({readGuid}) does not carry the list's address '{listAddress}' in its own domain ({server}): its mail there is {(string.IsNullOrWhiteSpace(readMail) ? "not set" : $"'{readMail}'")}. The catalog may not have caught up with a change to the group. Refusing to write.", null, null);

        return (null, readGuid, readDn);
    }

    // aud-a2j. The forest's global catalog as "host:3268", discovered from the forest the module
    // credential signs in to - never named or configured (Architectural Invariant 7). Lifted from
    // PowerShellProtectedGroupDirectory.GlobalCatalog, whose fail-closed shape this needs, rather
    // than shared with GroupManagementService.ResolveSearchGlobalCatalog, which caches in a static
    // and falls back to the local domain: a degraded group picker beats a broken one, but a
    // membership write that searched one domain is this finding. AddScript with the projection
    // inside PowerShell, not AddCommand and a property read: GlobalCatalogs read off the returned
    // object comes back empty in a fresh runspace (measured; ADDirectorySearchService.
    // ResolveGlobalCatalog). Not cached - read by each preflight and add, on the row's one runspace (sweep item 28). Returns
    // the endpoint, or null and the reason.
    private static (string? endpoint, string? error) ResolveForestGlobalCatalog(PowerShell ps, PSCredential credential)
    {
        try
        {
            ps.AddScript("param($c) (Get-ADForest -Credential $c -ErrorAction Stop).GlobalCatalogs | Select-Object -First 1")
              .AddArgument(credential);
            var host = ps.Invoke().FirstOrDefault(o => o is not null)?.ToString();
            if (ps.HadErrors)
                return (null, FirstError(ps) ?? "Get-ADForest reported an error");
            var endpoint = GlobalCatalogEndpoint(host);
            return endpoint is null ? (null, "the forest reported no global catalog") : (endpoint, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        finally
        {
            ps.Commands.Clear();
        }
    }

    // "host:3268" for a real host, null for none - never a bare ":3268". A failed host lookup once
    // produced exactly that string, and Get-ADGroup ACCEPTS it and quietly answers from the local
    // domain: the one-domain search this replaces, back without a sound (the incident is recorded at
    // ADDirectorySearchService.ResolveGlobalCatalog). Pure, so the rule is unit-tested.
    internal static string? GlobalCatalogEndpoint(string? host) =>
        string.IsNullOrWhiteSpace(host) ? null : $"{host.Trim()}:3268";

    // Why the room-list add has no controller to go to, as a clause: no writable controller of the domain of the list's
    // group was located, and the locator's reason.
    private static string NoRoomListController(string? groupDn, string? notLocated) =>
        $"no writable domain controller of the domain of its on-premises group {groupDn} could be located ({notLocated?.Trim().TrimEnd('.')})";

    // A membership read before the write that could not be answered, naming the domain controller it is read on.
    private static string ReadOnController(string error, string controller) =>
        $"{Sentence(error)} The membership is read on domain controller {controller}.";

    // Whether the room is a member of its room list's on-prem group, from the group's own
    // linked member attribute - Get-ADGroup -Properties member, the repo's membership read
    // (Comms10kService.ReadMemberDns, GroupManagementService.GetMembersAsync). Not Get-ADGroupMember:
    // it resolves every member server-side, so Active Directory Web Services refuses a group past
    // MaxGroupOrMemberEntries (5,000 by default) and the read faults on a member in another domain
    // that cannot be chased; the attribute resolves nothing and comes back whole by range retrieval.
    // The group is read by its DN on controller, the writable domain controller of its domain located for the row's
    // room-list work - the preflight's check, the add's check before its write and its read-back all on the controller
    // the write goes to - and must answer as the objectGUID ResolveAdGroupGuid resolved. The room is the object proven by
    // objectGUID, compared by that object's DN - never by a name - so without its DN there is no answer. Shared by the
    // room-list preflight and the add, so all three read it the same way.
    // Returns (the error, false) when the question cannot be answered, never "not a member".
    // Assumes the ActiveDirectory module is already imported. It logs nothing - the two checks log a
    // refusal where it refuses the row, and the read-back's outcome is logged with the write's.
    private static (string? error, bool isMember) ReadOnPremListMembership(
        PowerShell ps, string? groupGuid, string? groupDn, string? roomDn, string roomListName, PSCredential credential,
        string controller)
    {
        if (string.IsNullOrWhiteSpace(roomDn))
            return ($"The room's AD object was read without a distinguished name, so whether it is already a member of on-prem room list '{roomListName}' cannot be determined.", false);

        ps.AddCommand("Get-ADGroup")
          .AddParameter("Identity", groupDn)
          .AddParameter("Properties", new[] { "member" })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop");
        ps.AddParameter("Server", controller);
        var found = ps.Invoke();
        if (ps.HadErrors)
            return (FirstError(ps) ?? $"Failed to read the membership of on-prem room list '{roomListName}'.", false);
        ps.Commands.Clear();

        var answered = found.Count == 1 ? found[0]?.Properties["ObjectGUID"]?.Value?.ToString() : null;
        if (answered is null || !string.Equals(answered, groupGuid, StringComparison.OrdinalIgnoreCase))
            return ($"Reading the membership of on-prem room list '{roomListName}' did not return its group ({groupGuid}): {found.Count} object(s) answered, ObjectGUID {answered ?? "none"}.", false);

        return (null, GroupManagementService.MemberDnsOf(found[0]).Contains(roomDn, StringComparer.OrdinalIgnoreCase));
    }

    // aud-a2l. Whether an error's TEXT says a write was refused because the value it adds is already
    // there. Since aud-a2n the second signal only: IsValueAlreadyPresentRefusal consults it when the error
    // carries no directory error code, because the text is localised and the code is not. Its message is
    // looked for in every exception the error carries (ExceptionsCarriedBy), since PowerShell may wrap the
    // cmdlet's own ("The running command stopped because ...: <message>"), carry it as the inner
    // exception, or hold it in the error record. The forms, case-insensitive: "already a member" (Win32
    // 1378, "The specified account name is already a member of the group.", the server's answer for a
    // member value already present), "already exists" (Win32 8205/8323, "The specified directory service
    // attribute or value already exists." / "... value already exists.", and ADSI's "The object already
    // exists.") and ENTRY_EXISTS (the LDAP diagnostic, "problem 6005 (ENTRY_EXISTS)"). *Assumption,
    // documented error text, not probed - no live directory call is made here.* A form not matched - a
    // localised message with no code - is told as another write error; the read-back decides the row.
    internal static bool IsDuplicateMemberValue(Exception error) =>
        ExceptionsCarriedBy(error).Any(e => IsDuplicateMemberValue(e.Message));

    internal static bool IsDuplicateMemberValue(string? message) =>
        message is not null && DuplicateMemberValueMarkers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] DuplicateMemberValueMarkers = ["already a member", "already exists", "ENTRY_EXISTS"];

    // aud-a2n. Whether a write error is Active Directory refusing the add because the value is already
    // there - by the error's code when it carries one, so the refusal is known in any language: LDAP 20
    // (attributeOrValueExists); LDAP 68 (entryAlreadyExists), which a domain controller returns for a member
    // value already present, with the extended error 00000562; that error, Win32 1378
    // (ERROR_MEMBER_IN_ALIAS); 8205 (ERROR_DS_ATTRIBUTE_OR_VALUE_EXISTS); 8305, as the approach names it;
    // and 8323 (ERROR_DS_ATT_VAL_ALREADY_EXISTS). A code outside these wins over a text that says otherwise:
    // only an error with no code at all is judged by its text (IsDuplicateMemberValue). The LDAP and Win32
    // numbers share the property, so an unrelated Win32 20 or 68 would read as a duplicate; a wrong verdict
    // here mislabels the outcome's detail only, since the read-back decides the row. *Assumption, recorded
    // in aud-a2n with the dev probe that would settle it, not probed:* which code - if any - the live
    // module raises; Comms10k measured an add of a member already present as a silent success.
    internal static bool IsValueAlreadyPresentRefusal(Exception error)
    {
        var codes = ExceptionsCarriedBy(error).Select(DirectoryErrorCode).OfType<int>().ToList();
        return codes.Count > 0
            ? codes.Any(ValueAlreadyPresentCodes.Contains)
            : IsDuplicateMemberValue(error);
    }

    private static readonly HashSet<int> ValueAlreadyPresentCodes = [20, 68, 1378, 8205, 8305, 8323];

    private const string DirectoryExceptionTypeName = "Microsoft.ActiveDirectory.Management.ADException";

    // The ErrorCode of a directory exception: the type, or any base type, named
    // Microsoft.ActiveDirectory.Management.ADException - by name, as Comms10kReplaceWriter.IsRetryable
    // matches it, because the assembly ships with RSAT and is referenced nowhere, and read by reflection for
    // the same reason. 0 is no code, and so is a property that cannot be read: reading an error never throws.
    private static int? DirectoryErrorCode(Exception error)
    {
        for (var type = error.GetType(); type is not null; type = type.BaseType)
        {
            if (type.FullName != DirectoryExceptionTypeName)
                continue;
            try
            {
                return error.GetType().GetProperty("ErrorCode")?.GetValue(error) is int code && code != 0 ? code : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
        return null;
    }

    // Every exception an error carries, each once: itself, its inner exceptions, and the exception of each
    // error record PowerShell attached. Under -ErrorAction Stop the cmdlet's own exception - the one with the
    // code - sits in the thrown exception's ErrorRecord, not in its InnerException; a terminating error
    // carries it in both.
    private static IEnumerable<Exception> ExceptionsCarriedBy(Exception error)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(error);
        while (pending.Count > 0)
        {
            var e = pending.Pop();
            if (!seen.Add(e))
                continue;
            yield return e;
            if (e.InnerException is { } inner)
                pending.Push(inner);
            if (e is IContainsErrorRecord { ErrorRecord.Exception: { } recorded })
                pending.Push(recorded);
        }
    }

    // aud-a2n. How the detail of a membership the read-back confirmed - not this row's write - opens: after
    // a refusal of a value already there, or after any other write error. The two paths a reader, or a test,
    // can tell apart without parsing the error's own words.
    internal const string ConfirmedAfterRefusal = "Membership confirmed present after Active Directory refused the add as a value already there";

    internal const string ConfirmedAfterWriteError = "Membership confirmed present after Set-ADGroup reported an error";

    // aud-a2q. How the detail of City/State/Country the read-back found in place after Set-ADUser reported an error
    // opens - the attributes' sibling of ConfirmedAfterWriteError, so a reader, or a test, can tell the path without
    // parsing the error's own words.
    internal const string AttributesConfirmedAfterWriteError = "City/State/Country" + ConfirmedInPlaceAfterWriteError;

    // How that detail goes on after the name of what was written, for either attribute write on the room's AD account.
    private const string ConfirmedInPlaceAfterWriteError = " confirmed in place after Set-ADUser reported an error";

    /// <summary>
    /// The audit <c>extra</c> key for a room-list membership the read-back confirmed after the row's own
    /// on-prem write was refused or reported an error (aud-a2n): recorded where
    /// <see cref="ValidatedMailbox.DirectoryAuditKey"/> would have named a written object, which such a row
    /// does not (aud-a2g).
    /// </summary>
    public const string MembershipConfirmedAuditKey = "membershipConfirmedPresent";

    /// <summary>
    /// <paramref name="extra"/> with <paramref name="membershipConfirmed"/> under
    /// <see cref="MembershipConfirmedAuditKey"/>, created when absent; unchanged when there is none. Both Room
    /// Finder audit surfaces - the page and the bulk processor - call it, so they record the row alike.
    /// </summary>
    public static Dictionary<string, object?>? WithMembershipConfirmed(Dictionary<string, object?>? extra, string? membershipConfirmed)
    {
        if (membershipConfirmed is null)
            return extra;
        extra ??= new Dictionary<string, object?>();
        extra[MembershipConfirmedAuditKey] = membershipConfirmed;
        return extra;
    }

    /// <summary>
    /// The audit <c>extra</c> key for City/State/Country the read-back found in place after the row's own Set-ADUser
    /// reported an error (aud-a2q): recorded where <see cref="ValidatedMailbox.DirectoryAuditKey"/> would have named a
    /// written object, which such a row does not (aud-a2g) - the sibling of <see cref="MembershipConfirmedAuditKey"/>.
    /// </summary>
    public const string AttributesConfirmedAuditKey = "attributesConfirmedPresent";

    /// <summary>
    /// <paramref name="extra"/> with <paramref name="attributesConfirmed"/> under <see cref="AttributesConfirmedAuditKey"/>,
    /// created when absent; unchanged when there is none. Both Room Finder audit surfaces call it beside
    /// <see cref="WithMembershipConfirmed"/>, so they record the row alike.
    /// </summary>
    public static Dictionary<string, object?>? WithAttributesConfirmed(Dictionary<string, object?>? extra, string? attributesConfirmed)
    {
        if (attributesConfirmed is null)
            return extra;
        extra ??= new Dictionary<string, object?>();
        extra[AttributesConfirmedAuditKey] = attributesConfirmed;
        return extra;
    }

    /// <summary>The <c>extra</c> key naming the side a row of its own records: the on-premises side of a synced room's room type.</summary>
    public const string SideAuditKey = "side";

    /// <summary>The <c>extra</c> key for what became of that side (<see cref="RoomTypeOnPremState"/>).</summary>
    public const string SideStateAuditKey = "sideState";

    /// <summary>The value of <see cref="SideAuditKey"/> on the on-premises side's row.</summary>
    public const string OnPremisesSide = "OnPremises";

    /// <summary>
    /// The <c>extra</c> key for the Active Directory object an on-premises write was sent to when the write is not known to
    /// have been made, so <see cref="ValidatedMailbox.DirectoryAuditKey"/> names nothing for it.
    /// </summary>
    public const string AttemptedDirectoryObjectAuditKey = "attemptedDirectoryObject";

    /// <summary>
    /// <paramref name="extra"/> filed Undetermined when <paramref name="undetermined"/>, created when absent; unchanged
    /// otherwise. A Room Type apply whose on-premises outcome is not known is neither a success nor a failed change.
    /// </summary>
    public static Dictionary<string, object?>? WithUndetermined(Dictionary<string, object?>? extra, bool undetermined)
    {
        if (!undetermined)
            return extra;
        extra ??= new Dictionary<string, object?>();
        extra["result"] = nameof(AuditResult.Undetermined);
        return extra;
    }

    /// <summary>
    /// The result an apply's row is filed under, from the same two facts its audit call is given: Undetermined when
    /// <see cref="WithUndetermined"/> files it so, otherwise Success or Failed from <paramref name="success"/>. A trace
    /// operation the apply opens completes with it.
    /// </summary>
    public static AuditResult FiledAs(bool success, bool undetermined) =>
        undetermined ? AuditResult.Undetermined : success ? AuditResult.Success : AuditResult.Failed;

    /// <summary>
    /// The <c>extra</c> key, on every audit row of a Room Finder or Room Type apply, saying whether the apply did not
    /// complete and at least one of its writes was answered as done by its own command: a JSON boolean, false on a
    /// success, a refusal, an apply that wrote nothing, and one whose only writes in place were read back after a lost
    /// reply or an error.
    /// </summary>
    public const string PartiallyWrittenAuditKey = "partiallyWritten";

    /// <summary>
    /// The <c>extra</c> key, on every audit row of a Room Finder or Room Type apply, listing what the apply found already
    /// in place before it sent anything for it, or was answered as already so - never what a read showed after a lost
    /// reply: a JSON array drawn from <see cref="CalendarPermissionInPlace"/>,
    /// <see cref="PermissionRemovalInPlace"/> and <see cref="RoomListMembershipInPlace"/>, empty when nothing was.
    /// </summary>
    public const string AlreadyInPlaceAuditKey = "alreadyInPlace";

    /// <summary>
    /// <paramref name="extra"/>, created when absent, with the two facts every apply row records:
    /// <see cref="PartiallyWrittenAuditKey"/> - true when <paramref name="applied"/> wrote at least one change and did
    /// not complete, false otherwise and for no result - and <see cref="AlreadyInPlaceAuditKey"/>.
    /// </summary>
    public static Dictionary<string, object?> WithApplyFacts(Dictionary<string, object?>? extra, RoomOperationResult? applied)
    {
        extra ??= new Dictionary<string, object?>();
        extra[PartiallyWrittenAuditKey] = applied is { Success: false, KnownWritten: true };
        extra[AlreadyInPlaceAuditKey] = applied?.AlreadyInPlaceKinds.ToArray() ?? [];
        return extra;
    }

    /// <summary>The <c>extra</c> key naming which on-premises write a side's row records.</summary>
    public const string SideWriteAuditKey = "sideWrite";

    /// <summary>The value of <see cref="SideWriteAuditKey"/> on the row of the room type tag, written on the room's AD account.</summary>
    public const string RoomTypeSideWrite = "RoomType";

    /// <summary>The value of <see cref="SideWriteAuditKey"/> on the row of the mail tip, written through on-premises Exchange.</summary>
    public const string MailTipSideWrite = "MailTip";

    /// <summary>
    /// The on-premises side's own audit rows for a Room Type apply on a synced room, under the operation's
    /// <paramref name="action"/>: one for the mail tip, when the apply had one to write or clear there, could not read
    /// it there or does not manage it, and one for the room type tag, in the order they are written. Each carries its
    /// own result, the reason when its write is not confirmed, the Active Directory object written when the read-back
    /// showed the write, and <c>mutationAttempted</c> false when nothing was sent. Writes nothing for an apply that has
    /// no on-premises side - a room that is not synced, or a refusal before any write. Both Room Type audit surfaces -
    /// the page and the bulk processor - call it, so they record the side alike.
    /// </summary>
    public static void LogOnPremRoomType(AuditService audit, string performedBy, string ipAddress, string action, string target,
        string ticket, ValidatedMailbox room, RoomOperationResult result, Dictionary<string, object?>? newValues = null)
    {
        // The mail tip's row carries the change the apply planned on-premises - the text the room held as its old value,
        // the type's as the new - and whether it was made.
        var (tipOld, tipNew) = WithMailTipChange(result, onPremises: true, newValues);
        // A mail tip that is not managed here, for a type that has none to set, left nothing undone: its row is not a
        // failure, and says in a field of its own that the mail tip is not managed here.
        var nothingDue = result.OnPremMailTip is { State: RoomTypeOnPremState.NotManaged }
            && result.MailTip is { Action: RoomMailTipAction.NotManaged, New: null };
        LogOnPremSide(audit, performedBy, ipAddress, action, target, ticket, room, result.OnPremMailTip, MailTipSideWrite, tipNew, tipOld,
            WithApplyFacts(WithMailTipOutcome(null, result, onPremises: true), result), nothingDue);
        LogOnPremSide(audit, performedBy, ipAddress, action, target, ticket, room, result.OnPremRoomType, RoomTypeSideWrite, newValues,
            more: WithApplyFacts(null, result));
    }

    /// <summary>
    /// The <c>extra</c> key, on the on-premises mail tip row of an apply whose type has no mail tip, for the sentence
    /// saying that a synced room's mail tip is not managed where no on-premises Exchange server is set. The row is not
    /// a failure - nothing was due that this deployment could do - so the sentence is not its error.
    /// </summary>
    public const string MailTipNotManagedAuditKey = "mailTipNotManaged";

    /// <summary>
    /// The <c>extra</c> key saying whether the mail tip change a row's old and new mail tip values describe was made:
    /// <c>Made</c>, <c>NotMade</c> or <c>NotKnown</c> (<see cref="RoomMailTipOutcome"/>). The values are the change as
    /// planned, whatever became of it; this says what did. On the row of a mail tip that could not be read on-premises
    /// it is <c>NotKnown</c> beside no values: none was read there, so none is recorded as what the room held. On the
    /// row of a mail tip that is not managed here - no on-premises Exchange server is set - it is <c>NotManaged</c>,
    /// beside no values either.
    /// </summary>
    public const string MailTipChangeAuditKey = "mailTipChange";

    /// <summary>
    /// The <c>extra</c> key, on the apply's own row, for the Active Directory object a synced room's mail tip was
    /// written on. Apart from <see cref="ValidatedMailbox.DirectoryAuditKey"/>, which on that row names the object the
    /// room type tag was written on: the two writes go to one account, and each identifier says whose it is.
    /// </summary>
    public const string MailTipDirectoryAuditKey = "mailTipWrittenDirectoryObject";

    /// <summary>
    /// <paramref name="extra"/> with what a Room Type apply's audit row records of the mail tip beside its old and new
    /// values, created when absent: whether the planned change was made, on the row of the side the mail tip is written
    /// on (<paramref name="onPremises"/>, as for <see cref="WithMailTipChange"/>); and, on the apply's own row, the
    /// object a synced room's mail tip was written on, named as the mail tip's.
    /// </summary>
    public static Dictionary<string, object?>? WithMailTipOutcome(Dictionary<string, object?>? extra, RoomOperationResult result, bool onPremises)
    {
        if (!onPremises && result.MailTipWrittenDirectoryObject is { } written)
            (extra ??= new Dictionary<string, object?>())[MailTipDirectoryAuditKey] = written;
        if (result.MailTip is { } tip && (tip.Writes || tip.Action is RoomMailTipAction.NotChecked or RoomMailTipAction.NotManaged)
            && tip.OnPremises == onPremises && result.MailTipOutcome is { } outcome)
        {
            (extra ??= new Dictionary<string, object?>())[MailTipChangeAuditKey] = outcome.ToString();
        }
        return extra;
    }

    /// <summary>The key a room's mail tip is recorded under in an audit row's old and new values.</summary>
    public const string MailTipAuditKey = "mailTip";

    /// <summary>
    /// The old and new values of the audit row that records the side a Room Type apply writes the room's mail tip on -
    /// the apply's own row for a room that is not synced, the on-premises mail tip row for a synced one
    /// (<paramref name="onPremises"/>). When the apply planned a mail tip write - the type's tip set, a different one
    /// replaced, a room type's cleared - the new values are <paramref name="newValues"/> with the type's text added,
    /// null for a tip cleared, and the old values are the text the room held, when it held one. They are the change as
    /// planned; whether it was made is recorded beside them (<see cref="WithMailTipOutcome"/>). Otherwise no old
    /// values, and <paramref name="newValues"/> as given, which is never changed.
    /// </summary>
    public static (Dictionary<string, object?>? OldValues, Dictionary<string, object?>? NewValues) WithMailTipChange(
        RoomOperationResult result, bool onPremises, Dictionary<string, object?>? newValues)
    {
        if (result.MailTip is not { Writes: true } tip || tip.OnPremises != onPremises)
            return (null, newValues);
        var with = newValues is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(newValues);
        with[MailTipAuditKey] = tip.New;
        return (tip.Previous is null ? null : new Dictionary<string, object?> { [MailTipAuditKey] = tip.Previous }, with);
    }

    private static void LogOnPremSide(AuditService audit, string performedBy, string ipAddress, string action, string target,
        string ticket, ValidatedMailbox room, RoomTypeOnPremOutcome? outcome, string write, Dictionary<string, object?>? newValues,
        Dictionary<string, object?>? oldValues = null, Dictionary<string, object?>? more = null, bool nothingDue = false)
    {
        if (outcome is not { } side)
            return;

        var settled = side.State is RoomTypeOnPremState.Written or RoomTypeOnPremState.ConfirmedInPlace || nothingDue;
        var extra = ValidatedMailbox.WithWrittenIdentity(null, room, side.State == RoomTypeOnPremState.Written ? side.DirectoryObject : null)
            ?? new Dictionary<string, object?>();
        if (more is not null)
        {
            foreach (var (key, value) in more)
                extra[key] = value;
        }
        extra[SideAuditKey] = OnPremisesSide;
        extra[SideWriteAuditKey] = write;
        extra[SideStateAuditKey] = side.State.ToString();
        if (side.State == RoomTypeOnPremState.ConfirmedInPlace)
            extra[AttributesConfirmedAuditKey] = side.Reason;
        if (nothingDue)
            extra[MailTipNotManagedAuditKey] = side.Reason;
        if (side.Sent && side.State != RoomTypeOnPremState.Written && side.DirectoryObject is not null)
            extra[AttemptedDirectoryObjectAuditKey] = side.DirectoryObject;
        if (!side.Sent)
            extra["mutationAttempted"] = false;

        audit.LogConferenceRoomAction(performedBy, ipAddress, action, target, settled, ticket,
            errorDetail: settled ? null : side.Reason, oldValues: oldValues, newValues: newValues,
            extra: WithUndetermined(extra, side.State == RoomTypeOnPremState.Unknown));
    }

    /// <summary>
    /// kd-7. The step the page's ticket refusals record as <c>refusedAt</c> (<see cref="WithRefusal"/>).
    /// </summary>
    public const string TicketRefusalStep = "TicketValidation";

    /// <summary>
    /// kd-7. <paramref name="extra"/> with the aud-a28 refusal fields - <c>refusedAt</c> = <paramref name="refusedAt"/> and
    /// <c>mutationAttempted</c> = false - created when absent; unchanged when <paramref name="refusedAt"/> is null. The page's
    /// ticket refusals pass it, so their rows say that nothing was sent to Exchange or the directory, which is what tells a
    /// refusal apart from a failed write.
    /// </summary>
    public static Dictionary<string, object?>? WithRefusal(Dictionary<string, object?>? extra, string? refusedAt) =>
        refusedAt is null ? extra : SelfGrantRefusalRecord.WithRefusalFields(extra, SelfGrantRefusalRecord.RefusalExtra(refusedAt));

    /// <summary>
    /// aud-a2r. The admin notification's row carrying <see cref="RoomOperationResult.DirectoryAttributesConfirmed"/>
    /// (<see cref="NotificationDetails"/>).
    /// </summary>
    public const string AttributesConfirmedNotificationRow = "City/State/Country";

    /// <summary>
    /// The admin notification's row carrying <see cref="RoomOperationResult.DirectoryAttributesConfirmed"/> for a Room Type
    /// apply: the room type tag the read-back found in place on-premises after the write reported an error.
    /// </summary>
    public const string RoomTypeConfirmedNotificationRow = "Room type (on-premises)";

    /// <summary>
    /// aud-a2r. The admin notification's row carrying <see cref="RoomOperationResult.DirectoryMembershipConfirmed"/>
    /// (<see cref="NotificationDetails"/>).
    /// </summary>
    public const string MembershipConfirmedNotificationRow = "Room list membership";

    /// <summary>
    /// aud-a2r. The detail rows of a Room Finder apply's admin notification: the room, then each directory write the
    /// read-back confirmed after the write reported an error, on a row of its own.
    /// </summary>
    /// <remarks>
    /// The page hands the notification a failure's message as its error and a success's as nothing, so a row the
    /// read-back settled after Set-ADUser or Set-ADGroup reported an error reached the administrators as a plain success,
    /// though the page, the result and the audit all said otherwise. The rows carry the text the audit records under
    /// <see cref="AttributesConfirmedAuditKey"/> and <see cref="MembershipConfirmedAuditKey"/>, by the audit's rule:
    /// whenever the result carries the detail, whatever the outcome - a partial whose City/State/Country were confirmed
    /// before a later step failed carries it beside its error. Never in the error field, which a success does not
    /// fill. A clean apply's rows are the room alone, as before. Pure, for testing.
    /// </remarks>
    /// <param name="attributesRow">
    /// The row <paramref name="attributesConfirmed"/> goes on, named for the attributes it speaks of: City/State/Country
    /// for a Room Finder apply, <see cref="RoomTypeConfirmedNotificationRow"/> for a Room Type apply.
    /// </param>
    /// <param name="mailTipConfirmed">
    /// A Room Type apply's mail tip that the read-back found in place on-premises after the write reported an error, on
    /// <see cref="MailTipConfirmedNotificationRow"/>.
    /// </param>
    public static Dictionary<string, string> NotificationDetails(string room, string? attributesConfirmed, string? membershipConfirmed,
        string attributesRow = AttributesConfirmedNotificationRow, string? mailTipConfirmed = null)
    {
        var details = new Dictionary<string, string> { ["Room"] = room };
        if (mailTipConfirmed is not null)
            details[MailTipConfirmedNotificationRow] = mailTipConfirmed;
        if (attributesConfirmed is not null)
            details[attributesRow] = attributesConfirmed;
        if (membershipConfirmed is not null)
            details[MembershipConfirmedNotificationRow] = membershipConfirmed;
        return details;
    }

    /// <summary>
    /// The admin notification's row carrying a Room Type apply's mail tip that the read-back found in place on-premises
    /// after the write reported an error.
    /// </summary>
    public const string MailTipConfirmedNotificationRow = "Mail tip (on-premises)";

    /// <summary>The administrators' notice of an apply or a job that wrote some of what it set out to and not all.</summary>
    public static readonly ModuleNoticeState PartialNotice = new("PARTIAL");

    /// <summary>The same, when beside what is known not done the outcome of a write is not known.</summary>
    public static readonly ModuleNoticeState PartialNotConfirmedNotice = new("PARTIAL - NOT CONFIRMED");

    /// <summary>The notice of a run that wrote nothing known, in which something failed and the outcome of a write is not known.</summary>
    public static readonly ModuleNoticeState FailedNotConfirmedNotice = new("FAILED - NOT CONFIRMED", IsFailure: true);

    /// <summary>
    /// The stated outcome of the administrators' notice of a run, from what it came to: null where the plain notice says
    /// it - SUCCESS when everything was done; FAILED when nothing was written and something is known not done; NOT
    /// CONFIRMED when the only parts not done are writes whose outcome is not known. Otherwise PARTIAL when something was
    /// written and something is known not done; PARTIAL - NOT CONFIRMED beside a write whose outcome is not known; and
    /// FAILED - NOT CONFIRMED when nothing was written, something is known not done and a write's outcome is not known.
    /// </summary>
    public static ModuleNoticeState? NoticeState(bool success, bool written, bool knownNotDone, bool notKnown) =>
        success || !knownNotDone ? null
        : written ? (notKnown ? PartialNotConfirmedNotice : PartialNotice)
        : notKnown ? FailedNotConfirmedNotice : null;

    /// <summary>
    /// The stated outcome of the administrators' notice of one apply (<see cref="NoticeState"/>). A Room Finder apply stops
    /// at the first step it does not complete, so one whose outcome is not known has nothing known not done.
    /// </summary>
    public static ModuleNoticeState? NoticeState(RoomOperationResult result) =>
        NoticeState(result.Success, result.Partial,
            result.Tally is { } tally ? tally.AnythingKnownNotDone || result.RecheckRefusal is not null : !result.Undetermined || result.RecheckRefusal is not null,
            result.Undetermined);

    /// <summary>
    /// The administrators' notice's rows of what an apply that did not complete came to, each kind apart, for an apply
    /// with a <see cref="RoomOperationResult.Tally"/>; for a success, only what it found already in place, when anything.
    /// </summary>
    public static Dictionary<string, string> WithTallyRows(Dictionary<string, string> details, RoomOperationResult? result)
    {
        // A success that rests in part on what was already in place, or on what was read back in place after a lost reply,
        // says so on its own row; so does a Room Finder apply that did not complete.
        if (result is { Success: true, AlreadyInPlace: { } inPlace })
            details[AlreadyInPlaceNotificationRow] = inPlace;
        // The on-premises writes confirmed in place after an error have rows of their own (NotificationDetails), so a
        // success does not list them twice.
        var afterLostReply = result?.InPlaceAfterLostReplyItems.Where(what => what is not (MailTipOnPremises or RoomTypeOnPremises)).ToList() ?? [];
        if (result is { Tally: null } or { Success: true } && afterLostReply.Count > 0)
            details[InPlaceAfterLostReplyNotificationRow] = WriteLedger.Listed(afterLostReply);
        if (result is not { Success: false, Tally: { } tally })
            return details;
        static string Said(List<string> what) => what.Count == 0 ? "nothing" : WriteLedger.Listed(what);
        details[WrittenNotificationRow] = Said(tally.Written);
        details[AlreadyInPlaceNotificationRow] = Said(tally.AlreadyInPlace);
        details[InPlaceAfterLostReplyNotificationRow] = Said(tally.InPlaceAfterLostReply);
        details[NotConfirmedNotificationRow] = Said(tally.NotConfirmed);
        details[FailedOrRefusedNotificationRow] = Said(tally.FailedOrRefused);
        details[NotAttemptedNotificationRow] = Said(tally.NotAttempted);
        return details;
    }

    public const string WrittenNotificationRow = "Written";
    public const string AlreadyInPlaceNotificationRow = "Already in place";
    public const string InPlaceAfterLostReplyNotificationRow = "In place after a lost reply or error";
    public const string NotConfirmedNotificationRow = "Not confirmed";
    public const string FailedOrRefusedNotificationRow = "Failed or refused";
    public const string NotAttemptedNotificationRow = "Not attempted";

    private static string? FirstError(PowerShell ps) =>
        ps.Streams.Error.Select(e => e.Exception?.Message ?? e.ToString())
          .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));

    // -------------------------------------------------------------------------
    // Helpers for preview/config
    // -------------------------------------------------------------------------

    private string BuildCustomAttribute9(RoomType type, string site)
    {
        if (type == RoomType.Restricted && site != "none")
            return $"RoomType:{site}-Restricted";
        return $"RoomType:{type}";
    }

    private string? GetMailTipForType(RoomType type, string site)
    {
        var tip = type switch
        {
            RoomType.Standard => null,
            RoomType.Video => VideoRoomMailTip,
            RoomType.Restricted when site == "ADGT" => AdgtRestrictedMailTip,
            RoomType.Restricted => RestrictedMailTip,
            RoomType.Exception => null,
            RoomType.CEO => null,
            RoomType.Executive => ExecMailTip,
            _ => null
        };
        // A tip with no text - a setting stored blank - is no mail tip: the type is then one that has none, in what
        // is sent and in what is decided alike, and never an empty tip written over the room's own.
        return MailTipText(tip) is null ? null : tip;
    }

    // The sites GetMailTipForType tells apart: no site, and the one site whose Restricted rooms have a tip of their own.
    private static readonly string[] MailTipSites = ["none", "ADGT"];

    /// <summary>
    /// The mail tips this module's room types set, as the module's settings stand now: what
    /// <see cref="GetMailTipForType"/> yields for every type at every site it tells apart, each as its text
    /// (<see cref="MailTipText"/>).
    /// </summary>
    private HashSet<string> ModuleMailTips()
    {
        var tips = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in Enum.GetValues<RoomType>())
        {
            foreach (var site in MailTipSites)
            {
                if (MailTipText(GetMailTipForType(type, site)) is { } tip)
                    tips.Add(tip);
            }
        }
        return tips;
    }

    // The module's built-in mail tips, apart from what the settings make of them now: the texts with no slot, and the
    // templates as the fixed text before and after their slot.
    private static readonly string[] FixedMailTips = [VideoRoomMailTip, ExecTipDefault];

    private static readonly (string Head, string Tail)[] SlottedMailTips =
        [(RestrictedTipHead, RestrictedTipTail), (RestrictedTipHead, AdgtRestrictedTipTail)];

    /// <summary>
    /// Whether a mail tip's text (<see cref="MailTipText"/>) is a room type's: one the settings produce now
    /// (<see cref="ModuleMailTips"/>), one of the module's built-in texts, or one of its built-in templates with any
    /// value in its slot - so a tip a room type set under an earlier contact address is still recognised. A text that
    /// is wholly a setting's, and was changed since a room was given it, matches none of these and cannot be
    /// recognised: it is left in place, and said not to match what the current settings produce.
    /// </summary>
    internal bool IsRoomTypeMailTip(string text) =>
        ModuleMailTips().Contains(text)
        || FixedMailTips.Contains(text, StringComparer.Ordinal)
        || SlottedMailTips.Any(template => FitsTemplate(text, template.Head, template.Tail));

    // Whether a text is a template's fixed head and tail around a slot of any value. The slot stands between spaces;
    // an empty one leaves the one space white space collapses to.
    private static bool FitsTemplate(string text, string head, string tail)
    {
        if (text.Length < head.Length + tail.Length
            || !text.StartsWith(head, StringComparison.Ordinal)
            || !text.EndsWith(tail, StringComparison.Ordinal))
            return false;
        var slot = text[head.Length..^tail.Length];
        return slot.Trim().Length == 0 || (slot[0] == ' ' && slot[^1] == ' ');
    }

    /// <summary>Why a mail tip a type with none meets is left in place, as a result says it after the tip.</summary>
    private const string MailTipNotRecognised = "it does not match a mail tip the current room-type settings produce";

    /// <summary>
    /// What an apply of <paramref name="type"/> does with a room's mail tip, from the tip the room holds on the side
    /// it is written on - <paramref name="held"/>, as Exchange reported it, and <paramref name="heldReported"/>, whether
    /// it reported one at all. A type that has a mail tip sets it over whatever is there. A type that has none clears
    /// the room's only when it is a room type's (<see cref="IsRoomTypeMailTip"/>): any other is left in place, and
    /// one that was not reported is not cleared, since it cannot be told whose it is. The apply acts on this and the
    /// Type CSV preview shows it, so the two cannot differ.
    /// </summary>
    internal RoomMailTipChange PlanMailTip(RoomType type, string site, string? held, bool heldReported, bool onPremises)
    {
        var typeTip = MailTipText(GetMailTipForType(type, site));
        var current = heldReported ? MailTipText(held) : null;
        if (typeTip is not null)
        {
            var replaces = current is not null && !string.Equals(current, typeTip, StringComparison.Ordinal);
            return new RoomMailTipChange(replaces ? RoomMailTipAction.Replace : RoomMailTipAction.Set, current, typeTip, onPremises);
        }

        if (!heldReported)
            return new RoomMailTipChange(RoomMailTipAction.NotRead, null, null, onPremises);
        if (current is null)
            return new RoomMailTipChange(RoomMailTipAction.None, null, null, onPremises);
        return new RoomMailTipChange(IsRoomTypeMailTip(current) ? RoomMailTipAction.Clear : RoomMailTipAction.Leave, current, null, onPremises);
    }

    /// <summary>A mail tip as a result quotes it: its text in quotes, or "no mail tip".</summary>
    private static string SaidTip(string? tip) => tip is null ? "no mail tip" : $"'{tip}'";

    // Why no mail tip was cleared for a type that has none, when the read of the room carried no mail tip at all.
    private static string MailTipNotReported(string exchange) =>
        $"{exchange} did not report whether the room holds a mail tip, so none was cleared: only a mail tip a room type sets is cleared.";

    // Why a synced room's mail tip on-premises is not known when on-premises Exchange answered for the room and its
    // answer carried no mail tip value: the cause a mail tip that was not checked is told with.
    private const string OnPremReturnedNoMailTipValue = "on-premises Exchange returned the room without a mail tip value.";

    // The copy of a synced room's mail tip Exchange Online shows, as a mail tip that was not checked quotes it: a copy,
    // which can be behind what the room holds on-premises. Null when the room was not read.
    private static string? ExchangeOnlineCopyBehind((bool Reported, string? Text)? shown) => shown is not { } copy ? null
        : copy.Reported ? $"Exchange Online currently shows {(copy.Text is { } text ? SaidTip(text) : "none")}; it can be behind."
        : "Exchange Online did not report the room's mail tip either.";

    /// <summary>How the mail tip of a synced room is told where no on-premises Exchange server is set, up to its colon.</summary>
    internal const string MailTipNotManagedHere =
        "The mail tip is not managed here, because no on-premises Exchange server is set (OnPremExchange:ServerUri)";

    /// <summary>
    /// The one sentence the mail tip of a synced room is told in where no on-premises Exchange server is set - by the
    /// result, on its audit row and in the preview: that it is not managed here, and why; for a type that has a mail
    /// tip, that it cannot be set until a server is set; what Exchange Online shows of the room's, as information; and,
    /// for a type that has none, that a mail tip left from an earlier type is to be cleared by hand.
    /// </summary>
    /// <param name="typeTip">The type's mail tip, or null for a type that has none.</param>
    /// <param name="shown">Exchange Online's copy of the room's mail tip - whether it was reported, and its text - or null when the room was not read.</param>
    internal static string MailTipNotManaged(string? typeTip, (bool Reported, string? Text)? shown)
    {
        var shows = shown is not { } copy ? "what Exchange Online shows of the room's was not read"
            : !copy.Reported ? "Exchange Online did not report the room's mail tip"
            : $"Exchange Online currently shows {(copy.Text is { } text ? SaidTip(text) : "none")}";
        return typeTip is null
            ? $"{MailTipNotManagedHere}: {shows}, and a mail tip left from an earlier room type must be cleared by hand."
            : $"{MailTipNotManagedHere}: the type's mail tip {SaidTip(typeTip)} cannot be set until a server is set, and {shows}.";
    }

    private string? GetAdditionalResponseForType(RoomType type, string site)
    {
        return type switch
        {
            RoomType.Standard => null,
            RoomType.Video => VideoRoomResponse,
            RoomType.Restricted when site == "ADGT" => AdgtRestrictedRoomResponse,
            RoomType.Restricted => RestrictedRoomResponse,
            RoomType.Exception => null,
            RoomType.CEO => CeoRoomResponse,
            RoomType.Executive => ExecRoomResponse,
            _ => null
        };
    }

    private (string defaultRights, string anonRights) GetDefaultAnonymousRights(RoomType type)
    {
        return type switch
        {
            RoomType.Standard => ("LimitedDetails", "AvailabilityOnly"),
            RoomType.Video => ("LimitedDetails", "AvailabilityOnly"),
            RoomType.Restricted => ("AvailabilityOnly", "AvailabilityOnly"),
            RoomType.Exception => ("Reviewer", "Reviewer"),
            RoomType.CEO => ("None", "None"),
            RoomType.Executive => ("AvailabilityOnly", "AvailabilityOnly"),
            _ => ("LimitedDetails", "AvailabilityOnly")
        };
    }

    private List<string> GetBookInPolicyGroups(RoomType type, string site, string arbiterEmail)
    {
        return type switch
        {
            RoomType.Standard => ["(AllBookInPolicy)"],
            RoomType.Video => ["(AllBookInPolicy)"],
            RoomType.Restricted when site == "ADGT" =>
                [AdgtAdminsGroup, ExecVPsGroup, ExecAdminsGroup, arbiterEmail, ExecCoordinatorsGroup],
            RoomType.Restricted =>
                [ConfAdminsGroup, ExecVPsGroup, ExecAdminsGroup, arbiterEmail, ExecCoordinatorsGroup],
            RoomType.Exception => [ExceptionGroup],
            RoomType.CEO => [CeoGroup],
            RoomType.Executive => [ExecVPsGroup, ExecAdminsGroup, ExecCoordinatorsGroup],
            _ => []
        };
    }

    private List<CalendarPermissionPreview> GetCalendarPermissionPreviews(
        RoomType type, string site, string arbiterEmail)
    {
        var perms = new List<CalendarPermissionPreview>();

        switch (type)
        {
            case RoomType.Standard:
            case RoomType.Video:
                perms.Add(new() { User = arbiterEmail, AccessRights = "Editor" });
                perms.Add(new() { User = ExecAdminsGroup, AccessRights = "Reviewer" });
                perms.Add(new() { User = ExecVPsGroup, AccessRights = "Editor" });
                break;
            case RoomType.Restricted:
                perms.Add(new() { User = ExecAdminsGroup, AccessRights = "Editor" });
                perms.Add(new() { User = ExecVPsGroup, AccessRights = "Editor" });
                perms.Add(new() { User = arbiterEmail, AccessRights = "Editor" });
                if (site == "ADGT")
                    perms.Add(new() { User = AdgtAdminsGroup, AccessRights = "Editor" });
                break;
            case RoomType.Exception:
                perms.Add(new() { User = ConfAdminsGroup, AccessRights = "Editor" });
                break;
            case RoomType.CEO:
                perms.Add(new() { User = CeoGroup, AccessRights = "Editor" });
                break;
            case RoomType.Executive:
                perms.Add(new() { User = ExecAdminsGroup, AccessRights = "Editor" });
                perms.Add(new() { User = ExecVPsGroup, AccessRights = "Editor" });
                break;
        }

        // ExecConfCoordinators for all non-CEO
        if (type != RoomType.CEO)
            perms.Add(new() { User = ExecCoordinatorsGroup, AccessRights = "Editor" });

        return perms;
    }
}

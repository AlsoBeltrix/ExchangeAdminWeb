using System.Security.Claims;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Authorization;

/// <summary>
/// A module admin's grant where it authorises a write - Module Configuration's save and its Verify actions for a module
/// admin who is not a global admin: the sign-in holds one of the module's admin groups, and the directory's answer for the
/// account (<see cref="OperatorAccessCheck"/>) shows it enabled and in one of them.
/// </summary>
/// <remarks>
/// With <see cref="CircuitRevalidationOptions.Enabled"/> off, decided on the sign-in alone, as every decision then is. What a
/// page renders for a module admin is still decided on the sign-in alone (<see cref="ModuleAdminService.IsModuleAdmin"/>).
/// </remarks>
public sealed class ModuleAdminAccess
{
    private readonly ModuleAdminService _moduleAdmins;

    // Null when the rule is off: revalidation switched off, or one built for a test of the sign-in alone.
    private readonly OperatorAccessCheck? _accessCheck;

    public ModuleAdminAccess(ModuleAdminService moduleAdmins, OperatorAccessCheck accessCheck, CircuitRevalidationOptions revalidation)
        : this(moduleAdmins)
    {
        ArgumentNullException.ThrowIfNull(accessCheck);
        ArgumentNullException.ThrowIfNull(revalidation);
        _accessCheck = revalidation.Enabled ? accessCheck : null;
    }

    /// <summary>Decides on the sign-in alone, as with revalidation switched off. Internal, so the container never builds it.</summary>
    internal ModuleAdminAccess(ModuleAdminService moduleAdmins)
    {
        _moduleAdmins = moduleAdmins;
    }

    /// <summary>
    /// Confirmed when <paramref name="user"/> is a module admin of <paramref name="moduleId"/> and the directory agrees;
    /// Refused when the sign-in or the directory says no; Unverified when the directory's answer could not be had, or the module admin store could not be read.
    /// </summary>
    public async Task<AccessCheckOutcome> DecideAsync(string moduleId, ClaimsPrincipal user)
    {
        // One read that says whether it succeeded: a module admin store that cannot be read is a check that could not be
        // made, never "not a module admin".
        if (!_moduleAdmins.TryGetAllGrants(out var stored))
            return AccessCheckOutcome.Unverified;

        var grants = GroupMembershipChecker.UsableSidsOnly(stored.TryGetValue(moduleId, out var loaded) ? loaded : []);
        if (grants.Count == 0 || !GroupMembershipChecker.IsMemberOfAny(GroupMembershipChecker.ExtractGroupClaims(user), grants))
            return AccessCheckOutcome.Refused;

        if (_accessCheck is null)
            return AccessCheckOutcome.Confirmed;

        var askedBy = $"ModuleAdmin {moduleId}";
        try
        {
            // An answer given at once - the account's recorded answer - was decided on the module's admin groups as they
            // are now: nothing was awaited between the read of the groups and the answer.
            var confirming = _accessCheck.ConfirmsOneOfAsync(user, grants, askedBy, CancellationToken.None);
            if (confirming.IsCompleted)
                return await confirming.ConfigureAwait(false);

            // The confirmation waited for a directory lookup, and the module's admin groups read before the wait may have
            // changed during it - a grant removed meanwhile must not confirm. They are read again, and the account's answer
            // the wait recorded is held against them as they are now.
            var waited = await confirming.ConfigureAwait(false);
            if (waited != AccessCheckOutcome.Confirmed)
                return waited;

            if (!_moduleAdmins.TryGetAllGrants(out var storedNow))
                return AccessCheckOutcome.Unverified;

            var now = GroupMembershipChecker.UsableSidsOnly(storedNow.TryGetValue(moduleId, out var groups) ? groups : []);
            if (now.Count == 0)
                return AccessCheckOutcome.Refused;

            // Asked of the answer just recorded, which the rule allows, so it is given at once. One that is not - the answer
            // was already too old to use when it arrived - cannot be held against the groups as they are now.
            var held = _accessCheck.ConfirmsOneOfAsync(user, now, askedBy, CancellationToken.None);
            return held.IsCompleted ? await held.ConfigureAwait(false) : AccessCheckOutcome.Unverified;
        }
        catch (Exception)
        {
            return AccessCheckOutcome.Unverified;
        }
    }
}

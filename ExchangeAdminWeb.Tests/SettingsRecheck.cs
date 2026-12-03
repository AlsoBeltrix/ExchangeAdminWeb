using System.Text.Json;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// What the settings pages' re-check tests share: the ways a permission is withdrawn once a save's first ask has passed, the
/// words each refusal is said in, what its record holds, and a count of a store's writes.
/// </summary>
internal static class SettingsRecheck
{
    public const string Denied = "Authorization check failed.";

    /// <summary>
    /// The policy refused, the circuit's principal replaced, the revocation mark set while the principal still passes, the
    /// store that decides the policy unreadable, another account signed in.
    /// </summary>
    public static TheoryData<string> Withdrawals => ["denied", "anonymous", "marked", "unreadable", "account"];

    /// <summary>
    /// Withdraws the permission once the save's first ask has passed, before its second: the principal is replaced as the
    /// first ask's policy is asked (it has read the operator by then), the rest as the second ask's is.
    /// </summary>
    public static void WithdrawAtTheRecheck(SettingsPageHarness h, string how, int firstAskCalls = 1)
    {
        var calls = 0;
        h.Asking = _ =>
        {
            calls++;
            if (calls == (how is "anonymous" or "account" ? firstAskCalls : firstAskCalls + 1))
                Withdraw(h, how);
        };
    }

    public static void Withdraw(SettingsPageHarness h, string how)
    {
        switch (how)
        {
            case "denied": h.AdminAllowed = false; break;
            case "anonymous": h.RevokeTheCircuit(); break;
            case "marked": h.MarkTheCircuitRevoked(); break;
            case "unreadable": h.PermissionStoreUnreadable = true; break;
            case "account": h.ChangeTheAccount(); break;
            default: throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    /// <summary>What the operator is shown for a withdrawal, before any write of the save or after one.</summary>
    public static string Expected(string how, bool afterAWrite, string denied = Denied) => how switch
    {
        "unreadable" => afterAWrite ? AuthorizationRecheck.UnreadableAfterAWrite : AuthorizationRecheck.UnreadableNothingWritten,
        "account" => AuthorizationRecheck.AccountChanged,
        _ => denied,
    };

    public static void AssertRefusedAtTheRecheck(SettingsPageHarness h, JsonElement record, string section, string how, string error)
    {
        Assert.Equal("Failed", Text(record, "result"));
        Assert.Equal(section, Text(record, "section"));
        Assert.Equal(h.AdminSam, Text(record, "user"));
        Assert.Equal(how == "account" ? WriteRefusal.AccountChangedStep : WriteRefusal.AuthorizationStep, Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.True(record.GetProperty(WriteRefusal.AtRecheckKey).GetBoolean());
        Assert.Equal(error, Text(record, "error"));
    }

    /// <summary>
    /// The authority a settings page hands a Verify service for a click allowed on the Admin Settings policy, over the
    /// harness's operator, authorization and revocation mark - for driving the service directly.
    /// </summary>
    public static WriteAuthority Authority(SettingsPageHarness h, string denied = Denied) =>
        new WritePermission(h.AuthState, h.Authorization, h.Revocation, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "a test's Verify write")
            .Requiring("AdminSettings", denied)
            .ForTarget(TargetProtection.NotAPrincipal("a Verify write is configuration, not a directory principal"));

    /// <summary>
    /// A Verify engine over every store's adapter whose directory is never asked: each read answers that it was not run, so
    /// every entry is "could not verify". Nothing reaches a directory, Exchange or a vault.
    /// </summary>
    public static DirectoryObjectVerifier NoDirectoryVerifier() =>
        new(new NoDirectory(),
            [
                new ProtectedPrincipalVerifyAdapter(),
                new ModuleGroupVerifyAdapter(VerifyIgnoreList.SectionAccessStore),
                new ModuleGroupVerifyAdapter(VerifyIgnoreList.ModuleAdminsStore),
                new ModuleConfigVerifyAdapter(),
            ], Microsoft.Extensions.Logging.Abstractions.NullLogger<DirectoryObjectVerifier>.Instance);

    private sealed class NoDirectory : IVerifyDirectoryAccess
    {
        public Task<VerifyDirectoryRun<T>> RunAsync<T>(Func<IVerifyDirectory, T> reads, CancellationToken cancellationToken) =>
            Task.FromResult(VerifyDirectoryRun<T>.NotRun("a stand-in that asks no directory"));
    }

    /// <summary>
    /// The operator a module admin of <paramref name="moduleId"/>, through the module admin grant as the app decides it: the
    /// sign-in holds the module's admin group, and the directory's answer for the account - in the group and enabled
    /// ("confirmed"), disabled ("disabled"), or none to be had (anything else) - is read through the real access check.
    /// </summary>
    /// <param name="duringTheLookup">
    /// Run once, on the directory lookup's worker before it reads: what changes while the grant's confirmation waits for
    /// the directory. Unset, the lookup only reads.
    /// </param>
    public static void GrantTheModuleAdminDecidedBy(SettingsPageHarness h, string directory, string moduleId, Action? duringTheLookup = null)
    {
        h.ModuleAdmins.SetModuleAdmins(moduleId, [SettingsPageHarness.AdminSid]);
        var options = new ExchangeAdminWeb.Authorization.CircuitRevalidationOptions(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60));
        var membership = new MembershipDirectory(directory);
        var pending = duringTheLookup;
        var check = new ExchangeAdminWeb.Authorization.OperatorAccessCheck(
            membership, new ExchangeAdminWeb.Authorization.AuthorizationGroupInventory(h.SectionAccess, h.ModuleAdmins, membership), options)
        {
            // Held a moment first, so the confirmation's caller is certainly waiting on the lookup when the change lands.
            BeforeRead = async () =>
            {
                await Task.Delay(50);
                Interlocked.Exchange(ref pending, null)?.Invoke();
            },
        };
        h.ModuleAdminAccess = new ExchangeAdminWeb.Authorization.ModuleAdminAccess(h.ModuleAdmins, check, options);
    }

    private sealed class MembershipDirectory(string state) : ExchangeAdminWeb.Authorization.IOperatorMembershipDirectory
    {
        public Task<ExchangeAdminWeb.Authorization.OperatorDirectoryMembership> GetMembershipAsync(string userSid, string? netBiosDomain, CancellationToken cancellationToken) =>
            state switch
            {
                "confirmed" => Task.FromResult(new ExchangeAdminWeb.Authorization.OperatorDirectoryMembership(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SettingsPageHarness.AdminSid }, AccountEnabled: true)),
                "disabled" => Task.FromResult(new ExchangeAdminWeb.Authorization.OperatorDirectoryMembership(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SettingsPageHarness.AdminSid }, AccountEnabled: false)),
                _ => Task.FromException<ExchangeAdminWeb.Authorization.OperatorDirectoryMembership>(
                    new ExchangeAdminWeb.Authorization.DirectoryUnavailableException("no domain controller answered (stand-in)")),
            };

        public string? TranslateGroupName(string groupName) => null;
    }

    /// <summary>Counts every write <paramref name="store"/> is asked for from now on.</summary>
    public static Func<int> CountWrites(AttributeEditorHarness.SwitchableStore store)
    {
        var writes = 0;
        Action arm = null!;
        arm = () =>
        {
            writes++;
            store.BeforeWrite = arm;
        };
        store.BeforeWrite = arm;
        return () => writes;
    }

    public static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}

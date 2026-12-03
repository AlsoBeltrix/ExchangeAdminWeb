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

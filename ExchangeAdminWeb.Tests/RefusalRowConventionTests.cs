using System.Text.Json;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one shape every refusal row's fields take: <c>refusedAt</c>, then <c>mutationAttempted</c> false, then - only for a
/// refusal found at a re-check - <c>foundAtRecheck</c> true, after whatever fields of its own the row carries. Built by
/// <see cref="SelfGrantRefusalRecord.RefusalExtra"/> (or a shared refusal's <see cref="WriteRefusal.Extra"/>) and added to
/// a row's own dictionary by <see cref="SelfGrantRefusalRecord.WithRefusalFields"/>.
/// </summary>
public sealed class RefusalRowConventionTests
{
    [Fact]
    public void TheRefusalsFields_FollowTheRowsOwn_InTheBuildersOrder()
    {
        var own = new Dictionary<string, object?> { ["member"] = "jdoe", ["memberDn"] = "CN=jdoe" };

        var extra = SelfGrantRefusalRecord.WithRefusalFields(own, SelfGrantRefusalRecord.RefusalExtra("TicketValidation"));

        Assert.Same(own, extra);
        Assert.Equal(["member", "memberDn", "refusedAt", "mutationAttempted"], extra.Keys);
        Assert.Equal("TicketValidation", extra["refusedAt"]);
        Assert.Equal(false, extra["mutationAttempted"]);
    }

    [Fact]
    public void NoDictionaryHandedIn_IsTheBuildersOwn()
    {
        var extra = SelfGrantRefusalRecord.WithRefusalFields(null, SelfGrantRefusalRecord.RefusalExtra("JobState"));

        Assert.Equal(SelfGrantRefusalRecord.RefusalExtra("JobState"), extra);
        Assert.Equal(["refusedAt", "mutationAttempted"], extra.Keys);
    }

    [Fact]
    public void ARefusalFoundAtTheRecheck_SaysSoLast()
    {
        var refusal = new WriteRefusal("Authorization denied.", WriteRefusal.AuthorizationStep, AtRecheck: true);

        var extra = SelfGrantRefusalRecord.WithRefusalFields(new Dictionary<string, object?> { ["old_JobType"] = "T" }, refusal.Extra());

        Assert.Equal(["old_JobType", "refusedAt", "mutationAttempted", WriteRefusal.AtRecheckKey], extra.Keys);
        Assert.Equal(true, extra[WriteRefusal.AtRecheckKey]);
    }

    /// <summary>
    /// A stored row's refusal fields, as the convention writes them: <c>refusedAt</c> = <paramref name="refusedAt"/>,
    /// immediately followed by <c>mutationAttempted</c> false, immediately followed by <c>foundAtRecheck</c> true when
    /// <paramref name="foundAtRecheck"/>, and no <c>foundAtRecheck</c> otherwise.
    /// </summary>
    internal static void AssertRefusalShape(JsonElement row, string refusedAt, bool foundAtRecheck = false)
    {
        var names = row.EnumerateObject().Select(p => p.Name).ToList();
        var at = names.IndexOf("refusedAt");
        Assert.True(at >= 0, "the row carries no refusedAt");
        Assert.Equal(refusedAt, row.GetProperty("refusedAt").GetString());
        Assert.True(at + 1 < names.Count && names[at + 1] == "mutationAttempted",
            $"mutationAttempted does not follow refusedAt: {string.Join(", ", names)}");
        Assert.Equal(JsonValueKind.False, row.GetProperty("mutationAttempted").ValueKind);
        if (foundAtRecheck)
        {
            Assert.True(at + 2 < names.Count && names[at + 2] == WriteRefusal.AtRecheckKey,
                $"foundAtRecheck does not follow mutationAttempted: {string.Join(", ", names)}");
            Assert.Equal(JsonValueKind.True, row.GetProperty(WriteRefusal.AtRecheckKey).ValueKind);
        }
        else
        {
            Assert.DoesNotContain(WriteRefusal.AtRecheckKey, names);
        }
    }
}

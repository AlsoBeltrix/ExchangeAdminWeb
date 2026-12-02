using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A calendar level that was set is told to the grantee and the owner by the level the entry was left at, never as
/// access granted: a Set to None, or to a level lower than before, takes access away. A CSV run's mail lists each row's
/// level. A removal and every mailbox right are told as before.
/// </summary>
public sealed class CalendarLevelSetNoticeTests
{
    private const string Admin = "admin@contoso.test";

    [Fact]
    public void TheOwnerOfACalendarWhoseDefaultEntryIsSetToNone_IsToldItWasSetToNone_NotGranted()
    {
        var (subject, body) = EmailService.OwnerMail("Default", Admin, "Calendar None", isGrant: true);

        Assert.Equal("Access to Your Calendar Has Been Changed", subject);
        Assert.Contains("The access of Default to your calendar has been set to the level below:", body, StringComparison.Ordinal);
        Assert.Contains("Calendar None", body, StringComparison.Ordinal);
        Assert.Contains("gives the user no access", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Granted", body, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGranteeOfACalendarLevel_IsToldTheLevelItWasSetTo_NotGranted()
    {
        var (subject, body) = EmailService.UserMail("shared@contoso.test (Calendar)", Admin, "Calendar Reviewer", isGrant: true);

        Assert.Equal("Calendar Access Changed", subject);
        Assert.Contains("has been set to the level below:", body, StringComparison.Ordinal);
        Assert.Contains("Calendar Reviewer", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Granted", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ACsvRunsOwnerMail_ListsEachRowsLevel_AndSaysNoGrant()
    {
        (string, string)[] changes = [("u1@contoso.test", "Calendar Reviewer"), ("Default", "Calendar None")];

        var (subject, body) = EmailService.OwnerDigestMail(changes, Admin, isGrant: true);

        Assert.Equal("Access to Your Calendar Has Been Changed", subject);
        Assert.Contains("set to the level listed beside each", body, StringComparison.Ordinal);
        Assert.Contains("<td>Default</td><td>Calendar None</td>", body, StringComparison.Ordinal);
        Assert.Contains("<td>u1@contoso.test</td><td>Calendar Reviewer</td>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Granted", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ACsvRunsGranteeMail_ListsEachRowsLevel_AndSaysNoGrant()
    {
        (string, string)[] changes = [("a@contoso.test (Calendar)", "Calendar Editor"), ("b@contoso.test (Calendar)", "Calendar None")];

        var (subject, body) = EmailService.UserDigestMail(changes, Admin, isGrant: true);

        Assert.Equal("Calendar Access Changed", subject);
        Assert.Contains("<td>b@contoso.test (Calendar)</td><td>Calendar None</td>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Granted", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ARemovalAndAMailboxRight_AreToldAsBefore()
    {
        Assert.Equal("Access to Your Calendar Has Been Removed", EmailService.OwnerMail("u1@contoso.test", Admin, "Calendar Access", isGrant: false).Subject);
        Assert.Equal("Access to Your Mailbox Has Been Granted", EmailService.OwnerMail("u1@contoso.test", Admin, "FullAccess", isGrant: true).Subject);
        Assert.Equal("Mailbox Access Granted", EmailService.UserMail("shared@contoso.test", Admin, "SendAs", isGrant: true).Subject);
        Assert.Equal("Mailbox Access Removed", EmailService.UserDigestMail([("shared@contoso.test", "FullAccess")], Admin, isGrant: false).Subject);
    }
}

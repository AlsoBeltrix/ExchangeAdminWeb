namespace ExchangeAdminWeb.Services;

/// <summary>
/// The sentence a page that writes on-premises Active Directory only adds to the result of a write that changed something:
/// the change was made there alone, and a cloud copy of the object, if it has one, shows it only after the next directory
/// sync. The app does not know whether the object is synced, so the sentence is conditional and true either way; it names
/// no interval and never says the cloud was changed. A result that failed, changed nothing or is unconfirmed never carries it.
/// </summary>
public static class OnPremisesSyncNote
{
    /// <summary>The sentence, for <paramref name="subject"/> such as "the group is" or "the account is".</summary>
    public static string Line(string subject) =>
        $"This change was made in on-premises Active Directory only: if {subject} synced to the cloud, the cloud shows it only after the next directory sync.";

    /// <summary><paramref name="message"/> followed by the sentence when <paramref name="changed"/>; the message alone otherwise.</summary>
    public static string After(string message, bool changed, string subject) =>
        changed ? $"{message} {Line(subject)}" : message;
}

namespace ExchangeAdminWeb.Services;

/// <summary>
/// The sentence a page that writes on-premises Active Directory only adds to the result of a write that changed something:
/// the change was made there alone, and the cloud shows it after the next sync only if the directory sync covers it. The
/// app knows neither whether the object nor whether the changed attribute or member is synced, so the sentence promises
/// neither; it names no interval and never says the cloud was changed. A result that failed, changed nothing or is
/// unconfirmed never carries it.
/// </summary>
public static class OnPremisesSyncNote
{
    /// <summary>The sentence.</summary>
    public const string Line =
        "This change was made in on-premises Active Directory only. If your directory sync covers it, the cloud shows it after the next sync.";

    /// <summary><paramref name="message"/> followed by the sentence when <paramref name="changed"/>; the message alone otherwise.</summary>
    public static string After(string message, bool changed) =>
        changed ? $"{message} {Line}" : message;
}

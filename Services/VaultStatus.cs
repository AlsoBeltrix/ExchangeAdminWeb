namespace ExchangeAdminWeb.Services;

/// <summary>
/// The read-only vault status Admin Settings shows. It is drawn only from what the process already holds - the outcome of
/// the connection file's read, if a secret read has made it, and the client's record of its last read - and it never says
/// the connection works before a read has worked.
/// </summary>
public static class VaultStatus
{
    public const string NotReadYet =
        "Vault: vault-connection.json has not been read yet. It is read at the first secret read after the application starts.";

    public const string NoReadYet = "No secret read has asked the vault yet.";

    public const string NoStoredLogin = "no stored login could be read under that name for this instance's account.";

    public const string LoginFailed = "the login to the Platform did not succeed (the application log has the reason).";

    public const string SecretNotReturned = "the vault did not return the secret (the application log has the reason).";

    public const string SecretIncomplete =
        "the vault returned the secret, but it lacks a field this application needs (the application log has the reason).";

    public const string Tip = "The vault connection ships with the application in vault-connection.json and cannot be changed here.";

    /// <summary>The status as the process holds it now. It reads no file and no stored login and asks the vault nothing.</summary>
    public static string Of(VaultConnectionSettings connectionFile, DelineaService vault) =>
        Text(connectionFile.Peek(), vault.LastRead());

    /// <summary>The status for <paramref name="connection"/> (null: the file has not been read) and the last read.</summary>
    public static string Text(VaultConnectionRead? connection, VaultLastRead? lastRead)
    {
        if (connection is null)
            return NotReadYet;

        if (connection.Connection is not { } vault)
            return "Vault: " + connection.Refusal;

        var opening = $"Vault: {vault.VaultUrl}, stored login '{vault.CredentialTarget}'. ";
        if (lastRead is null)
            return opening + NoReadYet;

        var at = Time(lastRead.At);
        return lastRead.Outcome switch
        {
            VaultReadOutcome.Worked => opening + $"The last secret read worked ({at}).",
            VaultReadOutcome.NoStoredLogin => opening + $"The last secret read failed ({at}): " + NoStoredLogin,
            VaultReadOutcome.LoginFailed => opening + $"The last secret read failed ({at}): " + LoginFailed,
            VaultReadOutcome.SecretIncomplete => opening + $"The last secret read failed ({at}): " + SecretIncomplete,
            _ => opening + $"The last secret read failed ({at}): " + SecretNotReturned,
        };
    }

    /// <summary>How the status writes a read's time: the server's local time, to the second.</summary>
    public static string Time(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
}

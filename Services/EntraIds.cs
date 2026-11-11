namespace ExchangeAdminWeb.Services;

/// <summary>What an Entra id string - a user's or a device's object id, as Graph or Intune gives it - says.</summary>
public static class EntraIds
{
    /// <summary>
    /// Whether the id names nothing: absent, empty, or the all-zero GUID Intune gives for a property it leaves unset. A
    /// value that is neither unset nor a GUID is not "none"; it is unreadable, and its caller refuses it.
    /// </summary>
    public static bool IsUnset(string? id) =>
        string.IsNullOrWhiteSpace(id) || (Guid.TryParse(id.Trim(), out var parsed) && parsed == Guid.Empty);
}

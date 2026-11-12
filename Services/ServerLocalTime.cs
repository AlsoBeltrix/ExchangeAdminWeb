namespace ExchangeAdminWeb.Services;

/// <summary>A stored time as the pages show it: on this server's clock, to the minute; blank when there is none.</summary>
public static class ServerLocalTime
{
    public static string ToMinute(DateTime? utc)
        => utc is null ? "" : utc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

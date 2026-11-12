namespace ExchangeAdminWeb.Services;

internal static class ODataLiteral
{
    /// <summary>
    /// One OData string literal for a filter that goes in a URL: the value, with any single quote doubled and then
    /// percent-escaped, between two literal quotes.
    /// </summary>
    /// <remarks>
    /// Only the value is escaped. The quotes are syntax: a service sent them, or the parentheses and commas around them,
    /// percent-encoded can answer 200 and match nothing.
    /// </remarks>
    internal static string String(string value) => $"'{Uri.EscapeDataString(value.Replace("'", "''"))}'";
}

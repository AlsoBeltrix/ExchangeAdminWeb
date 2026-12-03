using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A page's logger whose lines a test can read back: each line as it would be written, and the values handed to it by
/// placeholder name, so a test can ask which account a diagnostic line named.
/// </summary>
internal sealed class CapturingPageLogger<T> : ILogger<T>
{
    private readonly List<(string Text, IReadOnlyDictionary<string, object?> Values)> _lines = [];

    public IReadOnlyList<(string Text, IReadOnlyDictionary<string, object?> Values)> Lines
    {
        get
        {
            lock (_lines)
                return [.. _lines];
        }
    }

    /// <summary>The single line whose message template contains <paramref name="templatePart"/>.</summary>
    public IReadOnlyDictionary<string, object?> Single(string templatePart) =>
        Assert.Single(Lines, line => line.Values.TryGetValue("{OriginalFormat}", out var format)
            && format is string text && text.Contains(templatePart, StringComparison.Ordinal)).Values;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (var (key, value) in pairs)
                values[key] = value;
        }

        lock (_lines)
            _lines.Add((formatter(state, exception), values));
    }
}

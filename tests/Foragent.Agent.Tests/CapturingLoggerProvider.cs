using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Foragent.Agent.Tests;

/// <summary>
/// Records everything logged through it, at every level: the formatted
/// message, every structured state value, scope state and the full exception
/// text. Used to prove secrets never reach a log.
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<LogRecord> _records = new();

    public IReadOnlyCollection<LogRecord> Records => _records;

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, this);

    public ILoggerFactory CreateFactory() => LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(this));

    /// <summary>Every captured record as one string, to search for a canary.</summary>
    public string AllText()
    {
        var sb = new StringBuilder();
        foreach (var record in _records)
            sb.AppendLine(record.ToString());
        return sb.ToString();
    }

    public void Dispose()
    {
    }

    internal sealed record LogRecord(string Category, LogLevel Level, string Message, string State, string? Exception)
    {
        public override string ToString() => $"[{Level}] {Category}: {Message} | {State} | {Exception}";
    }

    private sealed class Logger(string category, CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            owner._records.Enqueue(new LogRecord(category, LogLevel.None, "(scope)", Describe(state), null));
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._records.Enqueue(new LogRecord(category, logLevel, formatter(state, exception), Describe(state), exception?.ToString()));

        private static string Describe<TState>(TState state)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
                return string.Join("; ", values.Select(kvp => $"{kvp.Key}={Render(kvp.Value)}"));
            return state?.ToString() ?? string.Empty;
        }

        private static string Render(object? value) => value switch
        {
            null => "null",
            string s => s,
            System.Collections.IEnumerable items => string.Join(",", items.Cast<object?>().Select(i => i?.ToString())),
            _ => value.ToString() ?? string.Empty,
        };
    }
}

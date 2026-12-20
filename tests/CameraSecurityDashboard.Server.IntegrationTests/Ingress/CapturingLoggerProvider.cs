using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>One log entry as the logging pipeline handed it to a provider, with its structured values.</summary>
internal sealed record CapturedLog(
    string Category,
    LogLevel Level,
    EventId EventId,
    string Message,
    Exception? Exception,
    IReadOnlyDictionary<string, object?> Properties);

/// <summary>
/// Records every entry of every category, so a test can assert what the server logged and, as importantly, what it did not
/// (a value it must log once, a secret it must never log).
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLog> _entries = new();

    public IReadOnlyList<CapturedLog> Entries => [.. _entries];

    /// <summary>The entries of <typeparamref name="TCategory"/>'s logger at exactly <paramref name="level"/>.</summary>
    public IReadOnlyList<CapturedLog> Of<TCategory>(LogLevel level) =>
        [.. _entries.Where(entry => entry.Category == typeof(TCategory).FullName && entry.Level == level)];

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    /// <summary>A logger for a class constructed by hand, with the category a logger factory would give it.</summary>
    public ILogger<TCategory> CreateLogger<TCategory>() =>
        new TypedLogger<TCategory>(CreateLogger(typeof(TCategory).FullName!));

    public void Dispose()
    {
    }

    private sealed class TypedLogger<TCategory>(ILogger inner) : ILogger<TCategory>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class Logger(string category, ConcurrentQueue<CapturedLog> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.GroupBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            entries.Enqueue(new CapturedLog(category, logLevel, eventId, formatter(state, exception), exception, properties));
        }
    }
}

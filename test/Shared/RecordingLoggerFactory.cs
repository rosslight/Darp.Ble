using Microsoft.Extensions.Logging;

namespace Darp.Ble.Testing;

/// <summary>
/// Records every log entry; optionally runs a callback for each entry, so a test can act at the moment the library logs
/// something
/// </summary>
internal sealed class RecordingLoggerFactory(Action<RecordingLoggerFactory.Entry>? onLog = null) : ILoggerFactory
{
    private readonly Action<Entry>? _onLog = onLog;

    public sealed record Entry(string Category, LogLevel Level, EventId EventId, Exception? Exception, string Message)
    {
        /// <summary> The properties of the scopes the entry was logged in, by their names </summary>
        public IReadOnlyDictionary<string, object?> ScopeProperties { get; init; } = new Dictionary<string, object?>();
    }

    private readonly List<Entry> _entries = [];
    private readonly LoggerExternalScopeProvider _scopes = new();

    /// <summary> What was logged so far; the library logs from several threads </summary>
    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (_entries)
                return [.. _entries];
        }
    }

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, this);

    public void AddProvider(ILoggerProvider provider) { }

    public void Dispose() { }

    private Dictionary<string, object?> CurrentScopeProperties()
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        _scopes.ForEachScope(
            static (scope, properties) =>
            {
                if (scope is not IEnumerable<KeyValuePair<string, object?>> entries)
                    return;
                foreach ((string name, object? value) in entries)
                    properties[name] = value;
            },
            properties
        );
        return properties;
    }

    private sealed class RecordingLogger(string category, RecordingLoggerFactory factory) : ILogger
    {
        private readonly string _category = category;
        private readonly RecordingLoggerFactory _factory = factory;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var entry = new Entry(_category, logLevel, eventId, exception, formatter(state, exception))
            {
                ScopeProperties = _factory.CurrentScopeProperties(),
            };
            lock (_factory._entries)
                _factory._entries.Add(entry);
            _factory._onLog?.Invoke(entry);
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => _factory._scopes.Push(state);
    }
}

using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

namespace AllAboard.Tests.Integration.Support;

/// <summary>Keeps every warning and error that anything logs, including EF Core.</summary>
public sealed class RecordedWarnings : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> _messages = new();

    public IReadOnlyCollection<string> Messages => _messages;

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TScope>(TScope state)
        where TScope : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TLogState>(
        LogLevel logLevel,
        EventId eventId,
        TLogState state,
        Exception? exception,
        Func<TLogState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            _messages.Enqueue($"{logLevel}: {formatter(state, exception)}");
        }
    }

    public void Dispose()
    {
        // Nothing to release.
    }
}

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Boundwright.Supervisor.Tests;

/// <summary>
/// Records every formatted log line so a test can assert the Supervisor keeps a failed adapter's redacted reason.
/// SPEC §11.2, §11.4.
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _messages = new();

    public IReadOnlyCollection<string> Messages => _messages;

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _messages);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            messages.Enqueue($"{category} [{logLevel}] {formatter(state, exception)} {exception}");
        }
    }
}

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class LogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();
    private readonly ConcurrentQueue<LogLevel> _levels = new();

    public IReadOnlyCollection<string> Entries => _entries.ToArray();
    public IReadOnlyCollection<LogLevel> Levels => _levels.ToArray();

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(_entries, _levels);

    public void Dispose()
    {
    }

    private sealed class CaptureLogger(ConcurrentQueue<string> entries, ConcurrentQueue<LogLevel> levels) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (exception is not null)
                message += Environment.NewLine + exception;
            entries.Enqueue(message);
            levels.Enqueue(logLevel);
        }
    }
}

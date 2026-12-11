using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>Captures every log entry a host writes at <see cref="LogLevel.Information"/> or above: its category, level and formatted message.</summary>
internal sealed class CapturedLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<(string Category, LogLevel Level, string Message)> _entries = new();

    public IReadOnlyList<(string Category, LogLevel Level, string Message)> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    /// <summary>Waits until an entry satisfies <paramref name="match"/>, and returns it.</summary>
    public async Task<(string Category, LogLevel Level, string Message)> WaitForAsync(Func<(string Category, LogLevel Level, string Message), bool> match)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            if (Entries.FirstOrDefault(match) is { Message: not null } found)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), guard.Token);
        }
    }

    private sealed class Logger(string category, ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                entries.Enqueue((category, logLevel, formatter(state, exception)));
            }
        }
    }
}

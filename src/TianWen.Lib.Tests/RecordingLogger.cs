using System;
using System.Collections.Concurrent;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace TianWen.Lib.Tests;

/// <summary>
/// Keeps every entry logged, formatted, which is the one thing a test of "this was said" asks of a log. As a provider it is the log of
/// everything that takes its logger from one, whatever its category.
/// </summary>
/// <param name="echo">Is told all of it too, a test's own output for example; null for nobody.</param>
internal sealed class RecordingLogger(ILogger? echo = null) : ILogger, ILoggerProvider
{
    private readonly ConcurrentQueue<(LogLevel Level, Exception? Exception, string Message)> _entries = new();

    public (LogLevel Level, Exception? Exception, string Message)[] Entries => [.. _entries];

    public string[] Messages => [.. _entries.Select(e => e.Message)];

    /// <summary>What was said at <paramref name="level"/>, in order.</summary>
    public string[] At(LogLevel level) => [.. _entries.Where(e => e.Level == level).Select(e => e.Message)];

    public ILogger CreateLogger(string categoryName) => this;

    public void Dispose()
    {
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        _entries.Enqueue((logLevel, exception, formatter(state, exception)));
        echo?.Log(logLevel, eventId, state, exception, formatter);
    }
}

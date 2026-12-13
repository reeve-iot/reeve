using AwesomeAssertions;
using Microsoft.Extensions.Logging;

namespace Reeve.Tests.Shared;

public sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly object gate = new();
    private readonly List<string> problems = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel < LogLevel.Warning)
        {
            return;
        }

        var line = $"{logLevel}: {formatter(state, exception)}{(exception is null ? string.Empty : Environment.NewLine + exception)}";
        lock (gate)
        {
            problems.Add(line);
        }
    }

    public void ShouldHaveLoggedNoWarningsOrErrors()
    {
        lock (gate)
        {
            problems.Should().BeEmpty("a sweep that logs a warning or an error did not do what the test reads from its silence");
        }
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class WarningTrackingLogger<T> : ILogger<T>
{
    private readonly List<string> problems = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= LogLevel.Warning)
        {
            lock (problems)
            {
                problems.Add($"{logLevel}: {formatter(state, exception)} {exception}");
            }
        }
    }

    public void AssertNoWarningsOrErrors()
    {
        lock (problems)
        {
            problems.Should().BeEmpty("the service logged a warning or error instead of finishing its work");
        }
    }
}

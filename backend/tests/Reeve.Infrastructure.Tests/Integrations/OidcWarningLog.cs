using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Integrations;

internal sealed class OidcWarningLog : ILogger<ManagedOidcLocalLoginMonitor>
{
    private readonly SemaphoreSlim signal = new(0);
    private readonly List<string> warnings = [];

    public IReadOnlyList<string> Warnings
    {
        get
        {
            lock (warnings) return warnings.ToArray();
        }
    }

    public async Task NextWarningAsync() =>
        (await signal.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("a warning should have been logged");

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel != LogLevel.Warning) return;
        lock (warnings) warnings.Add(formatter(state, exception));
        signal.Release();
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class AdministratorPasswordSignInWarningTests
{
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void A_start_with_the_setting_on_warns_once(bool on, int warnings)
    {
        var logger = new CountingLogger();
        var warning = new AdministratorPasswordSignInWarning(logger);

        warning.PostConfigure(null, new OidcOptions { AdministratorPasswordSignIn = on });
        warning.PostConfigure(null, new OidcOptions { AdministratorPasswordSignIn = on });

        logger.Warnings.Should().Be(warnings);
    }

    private sealed class CountingLogger : ILogger<AdministratorPasswordSignInWarning>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Warnings += logLevel == LogLevel.Warning ? 1 : 0;
    }
}

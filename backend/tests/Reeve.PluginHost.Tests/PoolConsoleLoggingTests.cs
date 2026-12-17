using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Tests.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests;

[Collection(ConsoleOutputCollection.Name)]
public sealed class PoolConsoleLoggingTests
{
    [Theory]
    [InlineData(LogLevel.Debug, true)]
    [InlineData(LogLevel.Information, false)]
    public async Task A_plugin_debug_line_is_written_by_the_real_console_factory_only_when_the_grant_admits_it(LogLevel granted, bool written)
    {
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), TestIdentity.GrantOf([]) with { MinimumLogLevel = (int)granted });
        var captured = new StringWriter();
        var original = Console.Error;
        Console.SetError(captured);
        try
        {
            using (var factory = PoolConsoleLogging.Create(utcTimestamp: true))
            {
                await using var services = TestIdentity.Services(request, new ScriptedPoolCaller(), TimeProvider.System, factory);
                services.Logger.LogDebug("debug-line-of-the-plugin");
                services.Logger.LogInformation("information-line-of-the-plugin");
            }
        }
        finally
        {
            Console.SetError(original);
        }

        var output = captured.ToString();
        output.Contains("debug-line-of-the-plugin", StringComparison.Ordinal).Should().Be(written);
        output.Should().Contain("information-line-of-the-plugin");
    }
}

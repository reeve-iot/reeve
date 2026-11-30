using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.PluginAbstractions;
using Xunit;

namespace Examples.HelloWorldPlugin.Tests;

public class HelloWorldPluginTests
{
    private static HelloWorldPlugin CreatePlugin(IReadOnlyDictionary<string, string>? config = null)
    {
        var mockHost = Substitute.For<IPluginHostServices>();
        mockHost.Logger.Returns(Substitute.For<ILogger>());
        return new HelloWorldPlugin(Guid.NewGuid(), config ?? new Dictionary<string, string>(), mockHost);
    }

    [Fact]
    public void GetHealth_ReturnsHealthyStatus()
    {
        var plugin = CreatePlugin();
        var before = DateTimeOffset.UtcNow;

        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Healthy);
        health.Message.Should().Contain("ready");
        health.CheckedAtUtc.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task StartAsync_Completes()
    {
        var plugin = CreatePlugin();

        await plugin.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StopAsync_Completes()
    {
        var plugin = CreatePlugin();

        await plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SendNotificationAsync_WithValidInput_Completes()
    {
        var plugin = CreatePlugin();

        await plugin.SendNotificationAsync("Test Title", "Test Message", cancellationToken: CancellationToken.None);
    }

    [Fact]
    public async Task DisposeAsync_Completes()
    {
        var plugin = CreatePlugin();

        await plugin.DisposeAsync();
    }
}

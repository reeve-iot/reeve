using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ConfigFlowOrchestratorTimeoutTests
{
    private static ConfigFlowOptions Opts() => new() { SubmitTimeoutMs = 30_000, PollingSubmitTimeoutMs = 180_000 };

    [Fact]
    public void Polling_step_uses_the_looser_polling_timeout()
    {
        ConfigFlowOrchestrator.EffectiveSubmitTimeoutMs(Opts(), "Polling").Should().Be(180_000);
    }

    [Theory]
    [InlineData("Form")]
    [InlineData("InfoMessage")]
    [InlineData("OAuth2")]
    [InlineData(null)]
    [InlineData("")]
    public void Non_polling_step_uses_the_default_timeout(string? mode)
    {
        ConfigFlowOrchestrator.EffectiveSubmitTimeoutMs(Opts(), mode).Should().Be(30_000);
    }
}

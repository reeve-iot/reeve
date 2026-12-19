using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class InProcessRefreshContextLifetimeTests
{
    private static readonly OAuthRefreshContext Context = new("https://provider.example/token", "client", "secret");

    [Theory]
    [InlineData(nameof(IReevePlugin.StopAsync))]
    [InlineData(nameof(IReevePlugin.DisposeAsync))]
    public async Task The_context_an_in_process_instance_registered_is_gone_when_its_stop_or_dispose_has_run(string member)
    {
        var instanceId = Guid.NewGuid();
        var calls = new PluginInstanceLifecycleCalls(new PluginAbandonedCalls(), TimeProvider.System, NullLogger.Instance);
        await calls.CallAsync(instanceId, nameof(IReevePlugin.StartAsync), calls.Deadline(), _ =>
        {
            OAuthRefreshContextRegistry.Register(instanceId, Context);
            return Task.CompletedTask;
        }, CancellationToken.None);
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeTrue();

        await calls.CallAsync(instanceId, member, calls.Deadline(), _ => Task.CompletedTask, CancellationToken.None);

        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse();
    }

    [Fact]
    public async Task The_context_is_kept_by_a_call_that_is_not_a_stop_or_a_dispose()
    {
        var instanceId = Guid.NewGuid();
        var calls = new PluginInstanceLifecycleCalls(new PluginAbandonedCalls(), TimeProvider.System, NullLogger.Instance);

        await calls.CallAsync(instanceId, nameof(IReevePlugin.StartAsync), calls.Deadline(), _ =>
        {
            OAuthRefreshContextRegistry.Register(instanceId, Context);
            return Task.CompletedTask;
        }, CancellationToken.None);

        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeTrue();
        await calls.CallAsync(instanceId, nameof(IReevePlugin.StopAsync), calls.Deadline(), _ => Task.CompletedTask, CancellationToken.None);
    }
}

using AwesomeAssertions;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Xunit;

namespace Reeve.PluginHost.Tests.Envelope;

public sealed class EnvelopeSendTests
{
    [Fact]
    public async Task A_message_under_way_when_its_silo_was_declared_dead_may_have_taken_effect() =>
        (await SendAsync(new SiloUnavailableException("The silo is gone."))).Should().BeOfType<CallResult.Unconfirmed>();

    private static Task<CallResult> SendAsync(Exception failure) =>
        EnvelopeSend.RunAsync(_ => Task.FromException<CallResult>(failure), null, TimeProvider.System, CancellationToken.None);
}

using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class HttpTests(NativeBuild build) : BehaviourTests(build)
{
    [Fact]
    public async Task A_request_to_the_endpoint_is_answered() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.HttpAsync("/hook", "POST", "Grüße");
        })).Should().Contain(line => line.Contains("Grüße") && line.Contains("x-method"));

    [Fact]
    public Task A_request_the_plugin_cannot_answer_fails() =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.HttpAsync("/broken");
        });
}

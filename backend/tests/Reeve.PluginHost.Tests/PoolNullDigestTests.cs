using AwesomeAssertions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolNullDigestTests
{
    [Fact]
    public async Task A_create_without_a_files_digest_is_refused_as_unavailable_and_loads_and_fetches_nothing()
    {
        var contexts = 0;
        await using var rig = await PoolRig.StartAsync(contextCreated: _ => Interlocked.Increment(ref contexts), typeContextCreated: _ => Interlocked.Increment(ref contexts));
        var request = rig.CreateRequest(Guid.NewGuid());
        request = request with { Grant = request.Grant with { AssemblyPath = PoolRig.BuildEntry, FilesDigest = null } };

        var refused = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));

        refused.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        refused.Message.Should().Contain("files digest");
        contexts.Should().Be(0);
        rig.Files.ListCalls.Should().Be(0);
        rig.Files.ReadCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_open_scope_without_a_files_digest_is_refused_as_unavailable_and_loads_and_fetches_nothing()
    {
        var contexts = 0;
        await using var rig = await PoolRig.StartAsync(contextCreated: _ => Interlocked.Increment(ref contexts), typeContextCreated: _ => Interlocked.Increment(ref contexts));

        var refused = await Assert.ThrowsAsync<PoolCallException>(
            () => rig.OpenScopeAsync(Guid.NewGuid(), assemblyPath: PoolRig.BuildEntry, filesDigest: null));

        refused.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        refused.Message.Should().Contain("files digest");
        contexts.Should().Be(0);
        rig.Files.ListCalls.Should().Be(0);
        rig.Files.ReadCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_describe_without_a_files_digest_is_refused_as_unavailable_and_loads_and_fetches_nothing()
    {
        var contexts = 0;
        await using var rig = await PoolRig.StartAsync(contextCreated: _ => Interlocked.Increment(ref contexts), typeContextCreated: _ => Interlocked.Increment(ref contexts));

        var refused = await Assert.ThrowsAsync<PoolCallException>(
            () => rig.DescribeAsync(new DescribeTypeRequest(PoolRig.BuildEntry, "pool-fixture", null)));

        refused.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        refused.Message.Should().Contain("files digest");
        contexts.Should().Be(0);
        rig.Files.ListCalls.Should().Be(0);
        rig.Files.ReadCalls.Should().Be(0);
    }
}

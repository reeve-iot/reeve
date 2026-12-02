using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PluginTypeDescriberTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("describer-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void The_descriptor_carries_every_member_of_the_factory()
    {
        var descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-fixture"));

        descriptor.PluginTypeId.Should().Be("pool-fixture");
        descriptor.DisplayName.Should().Be("Pool fixture");
        descriptor.Description.Should().NotBeNullOrWhiteSpace();
        descriptor.Category.Should().Be(PluginCategory.InputOutput);
        descriptor.ConfigurationSchema.Select(field => field.Name).Should().Equal("mode", "token");
        var mode = descriptor.ConfigurationSchema[0];
        mode.Type.Should().Be(PluginConfigFieldType.Select);
        mode.Sensitive.Should().BeFalse();
        mode.Options!.Select(option => option.Value).Should().Equal("ok", "throw", "hang");
        descriptor.ConfigurationSchema[1].Sensitive.Should().BeTrue();
        descriptor.DiscoveryMatchers.Should().ContainSingle();
        descriptor.RequestedPermissions.Should().Equal("devices.read");
        descriptor.RequestedDeviceTypes.Should().Equal("Switch");
        descriptor.RequestedHosts.Should().Equal("example.org");
        descriptor.DeploymentManifestJson.Should().BeNull();
        descriptor.IsSystem.Should().BeFalse();
        descriptor.FactoryCapabilities.Should().BeEmpty();
    }

    [Fact]
    public void A_missing_file_is_refused()
    {
        var refusal = Assert.Throws<PoolCallException>(() =>
            new PluginTypeDescriber().Describe(new DescribeTypeRequest(Path.Combine(_directory, "missing.dll"), "pool-fixture")));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
    }

    [Fact]
    public void A_file_that_is_not_an_assembly_is_refused()
    {
        var path = Path.Combine(_directory, "text.dll");
        File.WriteAllText(path, "not an assembly");

        var refusal = Assert.Throws<PoolCallException>(() =>
            new PluginTypeDescriber().Describe(new DescribeTypeRequest(path, "pool-fixture")));

        refusal.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
    }

    [Fact]
    public void Describing_leaves_no_load_context_alive()
    {
        var context = DescribeAndTrackContext();

        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        context.IsAlive.Should().BeFalse();
    }

    [Fact]
    public void Describing_a_factory_that_serialized_its_own_type_leaves_no_load_context_alive()
    {
        var context = DescribeAndTrackContext("pool-fixture-json");

        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        context.IsAlive.Should().BeFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DescribeAndTrackContext(string pluginTypeId = "pool-fixture")
    {
        WeakReference? tracked = null;
        var describer = new PluginTypeDescriber { ContextUsed = context => tracked = new WeakReference(context) };
        var descriptor = describer.Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), pluginTypeId));
        descriptor.PluginTypeId.Should().Be(pluginTypeId);
        return tracked!;
    }
}

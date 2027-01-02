using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginTypeResolverTests
{
    private const string TypeId = "acme.driver";

    private readonly PluginRegistry registry = TestPluginRegistry.Of();

    private InstalledPluginTypeResolver Resolver() => new(registry);

    private static IPluginFactory Factory()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(TypeId);
        return factory;
    }

    [Fact]
    public async Task A_loaded_type_is_answered()
    {
        var factory = Factory();
        registry.Register(factory, "1.0.0");

        (await Resolver().ResolveAsync($" {TypeId} ", CancellationToken.None)).Should().BeSameAs(factory);
    }

    [Fact]
    public async Task A_type_this_replica_has_not_loaded_is_not_installed()
    {
        await Resolver().Invoking(resolver => resolver.ResolveAsync(TypeId, CancellationToken.None))
            .Should().ThrowAsync<PluginTypeNotFoundException>();
    }

    [Fact]
    public async Task An_installed_type_this_host_refuses_is_reported_as_not_runnable_here()
    {
        registry.Refuse(new NativePluginRefusal(TypeId, "1.0.0", NativePluginRefusals.NotStored, "Install the plugin again."));

        await Resolver().Invoking(resolver => resolver.ResolveAsync(TypeId, CancellationToken.None))
            .Should().ThrowAsync<PluginTypeNotRunnableHereException>();
    }
}

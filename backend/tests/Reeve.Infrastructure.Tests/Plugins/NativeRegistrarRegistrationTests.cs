using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class NativeRegistrarRegistrationTests
{
    private static ServiceProvider BuildFocusedContainer()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton(Options.Create(new PluginsOptions()));
        services.AddSingleton(Options.Create(new PluginOAuthOptions()));

        services.AddSingleton(Reeve.Tests.Shared.TestTypeRegistry.Create());
        services.AddSingleton<Reeve.Application.Versioning.IHostRuntimeVersion>(Reeve.Application.Versioning.HostRuntimeVersion.Current);
        services.AddSingleton<Reeve.Application.Plugins.ITrustedKeysSource>(new Reeve.Tests.Shared.FixedTrustedKeysSource(Reeve.Application.Plugins.TrustedKeysConfig.Empty));
        services.AddSingleton(Pools.Pooled.NativeCatalogues.Over(new PluginsOptions()));
        services.AddSingleton(Pools.Pooled.NativeCatalogues.InertFactories());
        services.AddSingleton(new PluginRegistry(
            new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()));

        services.AddSingleton<Reeve.Infrastructure.Plugins.Runtime.ITargetableTypes>(
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes());
        services.AddSingleton(Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger>();
        services.AddSingleton(new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots>(new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots());
        services.AddSingleton(sp => Pools.Pooled.PooledPartsRig.RegistrarOver(
            new Pools.Pooled.FakeAssemblyPaths(),
            sp.GetRequiredService<Reeve.Infrastructure.Automations.WorkflowBlockRegistry>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>(Reeve.Tests.Shared.InertTypeVerification.Instance);
        services.AddSingleton<NativeRegistrar>();
        services.AddSingleton<INativePluginTypeRegistrar>(sp => sp.GetRequiredService<NativeRegistrar>());

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = false,
        });
    }

    [Fact]
    public void The_public_seam_resolves_to_the_NativeRegistrar_implementation()
    {
        using var provider = BuildFocusedContainer();

        provider.GetRequiredService<INativePluginTypeRegistrar>().Should().BeOfType<NativeRegistrar>();
    }

    [Fact]
    public void The_seam_and_the_concrete_type_are_the_same_singleton()
    {
        using var provider = BuildFocusedContainer();

        provider.GetRequiredService<INativePluginTypeRegistrar>()
            .Should().BeSameAs(provider.GetRequiredService<NativeRegistrar>());
    }

    [Fact]
    public async Task The_registrar_writes_into_the_same_live_registry_singleton()
    {
        using var provider = BuildFocusedContainer();
        var registry = provider.GetRequiredService<PluginRegistry>();
        var registrar = provider.GetRequiredService<NativeRegistrar>();

        (await registrar.RegisterFromDirectoryAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), null, CancellationToken.None))
            .Registered.Should().BeFalse();

        registry.TryRegister(new StubFactory("di.probe"), PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue();
        provider.GetRequiredService<PluginRegistry>().IsLoaded("di.probe").Should().BeTrue();
    }

    private sealed class StubFactory(string id) : IPluginFactory
    {
        public string PluginTypeId { get; } = id;
        public string DisplayName => PluginTypeId;
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
    }
}

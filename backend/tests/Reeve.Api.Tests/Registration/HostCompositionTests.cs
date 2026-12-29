using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Registration;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Api.Tests.Registration;

public sealed class HostCompositionTests
{
    private const string Database = "Host=db.invalid;Port=5432;Database=reeve;Username=reeve;Password=unused";

    [Fact]
    public void A_concurrent_start_set_in_configuration_cannot_break_the_start_order()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = "r",
            ["ConnectionStrings:PrimaryDatabase"] = Database,
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<HostOptions>(options => options.ServicesStartConcurrently = true);
        services.AddInfrastructure(configuration, new StubEnvironment());
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<HostOptions>>().Value.ServicesStartConcurrently.Should().BeFalse(
            "the hosted services are registered in the order they have to start in");
    }

    private static readonly string DeclaredKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray());

    private static IConfiguration ProductionConfiguration(bool trustedKeysManaged)
    {
        var settings = new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = "composition-test",
            ["ConnectionStrings:PrimaryDatabase"] = Database,
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };
        if (trustedKeysManaged) settings["Managed:TrustedKeys:Trusted:0:Key"] = DeclaredKey;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_production_composition_resolves_the_configuration_readers(bool trustedKeysManaged)
    {
        var configuration = ProductionConfiguration(trustedKeysManaged);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddReeveFeatureConfigs(configuration);
        await using var provider = services.BuildServiceProvider();

        var resolution = Task.Run(() =>
        {
            provider.GetRequiredService<IConfigView<AccessState>>();
            provider.GetRequiredService<IConfigView<Reeve.Infrastructure.Automations.Reconciling.AutomationState>>();
            provider.GetRequiredService<IConfigView<Reeve.Infrastructure.Workflows.Reconciling.WorkflowDefinitionState>>();
            provider.GetRequiredService<IConfigView<OidcConfig>>();
            provider.GetRequiredService<IFeatureConfig<OidcConfig>>();
            provider.GetRequiredService<IConfigView<Reeve.Infrastructure.Cameras.MediaPlane.StoredMediaPlaneSwitches>>();
            provider.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Security.EgressAllowlistSnapshot>>();
            provider.GetRequiredService<IFeatureConfig<HomeConfig>>();
            provider.GetRequiredService<IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>();
            provider.GetRequiredService<IFeatureConfig<Reeve.Application.Plugins.TrustedKeysConfig>>();
            var trustedKeys = provider.GetRequiredService<IFeatureConfig<Reeve.Application.Plugins.TrustedKeysConfig>>();
            trustedKeys.IsManaged.Should().Be(trustedKeysManaged);
            provider.GetRequiredService<Reeve.Application.Plugins.ITrustedKeysSource>().Should().BeOfType(trustedKeysManaged
                ? typeof(Reeve.Infrastructure.Plugins.ManagedTrustedKeysSource)
                : typeof(Reeve.Infrastructure.Plugins.DatabaseTrustedKeysSource), "the source and the feature config are one switch");
            provider.GetRequiredService<IDeviceViewerSnapshotProvider>();
            return provider.GetServices<IConfigSnapshot>().Select(snapshot => snapshot.Group).ToArray();
        });
        var finished = await Task.WhenAny(resolution, Task.Delay(TimeSpan.FromSeconds(10)));

        finished.Should().BeSameAs(resolution, "a circular dependency never finishes resolving");
        (await resolution).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(Enum.GetValues<ConfigGroup>());
    }

    [Fact]
    public async Task The_production_composition_resolves_every_registration_without_a_circular_dependency()
    {
        var configuration = ProductionConfiguration(trustedKeysManaged: false);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddSingleton(Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
        services.AddReeveFeatureConfigs(configuration);
        var singletons = services
            .Where(d => d.Lifetime == ServiceLifetime.Singleton && !d.ServiceType.ContainsGenericParameters)
            .Select(d => d.ServiceType).Distinct().ToArray();
        var scoped = services
            .Where(d => d.Lifetime == ServiceLifetime.Scoped && !d.ServiceType.ContainsGenericParameters)
            .Select(d => d.ServiceType).Distinct().ToArray();
        await using var provider = services.BuildServiceProvider();

        var resolution = Task.Run(() =>
        {
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceManager>();
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>();
            provider.GetServices<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>().ToArray();
            provider.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginInstanceManager>();
            var circular = new List<string>();
            foreach (var type in singletons)
            {
                Resolve(provider, type, circular);
            }

            using var scope = provider.CreateScope();
            foreach (var type in scoped)
            {
                Resolve(scope.ServiceProvider, type, circular);
            }

            Resolve(provider, typeof(IEnumerable<Microsoft.Extensions.Hosting.IHostedService>), circular);
            return circular;
        });

        var circular = await resolution.WaitAsync(TimeSpan.FromSeconds(60));

        circular.Should().BeEmpty("the host builds this graph at boot");
    }

    private static void Resolve(IServiceProvider provider, Type type, List<string> circular)
    {
        try
        {
            provider.GetService(type);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("circular dependency", StringComparison.Ordinal))
        {
            circular.Add($"{type.FullName}: {exception.Message}");
        }
        catch (Exception)
        {
        }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public string EnvironmentName { get; set; } = Environments.Production;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}

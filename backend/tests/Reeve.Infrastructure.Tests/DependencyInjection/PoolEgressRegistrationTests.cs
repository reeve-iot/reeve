using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class PoolEgressRegistrationTests
{
    [Fact]
    public async Task The_grants_are_one_instance_that_is_also_the_cleanup_of_unbound_instances()
    {
        var (_, provider) = Build();
        await using var _ = provider;

        var grants = provider.GetRequiredService<PoolEgressGrants>();
        provider.GetServices<IPooledBindingCleanup>().Count(cleanup => ReferenceEquals(cleanup, grants)).Should().Be(1);
        provider.GetServices<IPoolHostEndpoints>().Should().Contain(provider.GetRequiredService<EgressHostEndpoints>());
        provider.GetRequiredService<PoolEgressAccess>().Should().NotBeNull();
    }

    [Fact]
    public async Task Unbinding_an_instance_through_the_registered_services_refuses_its_credentials()
    {
        var (_, provider) = Build();
        await using var _ = provider;
        var grants = provider.GetRequiredService<PoolEgressGrants>();
        var instances = provider.GetRequiredService<PooledBindings>();
        var id = Guid.NewGuid();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<PluginEgressGate>().Returns(new PluginEgressGate(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), LanOnlyThroughOwnerAddresses: false),
            "p.type", id, id, NullLogger.Instance, new OpenEgressAlerts(), null, 1024));
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, PoolReplicaId.New(), host);
        var credentials = grants.Open(binding)!;
        instances.Bind(binding);
        var username = Encoding.UTF8.GetBytes(credentials.Username);
        var password = Encoding.UTF8.GetBytes(credentials.Password);
        (grants.Authenticate(username, password) is not null).Should().BeTrue("the credentials are accepted");

        instances.Unbind(binding);

        (grants.Authenticate(username, password) is null).Should().BeTrue("the credentials are refused");
    }

    private static bool Produces<T>(ServiceDescriptor descriptor, IServiceProvider provider)
    {
        if (descriptor.ImplementationType is { } type)
        {
            return type == typeof(T);
        }

        try
        {
            return descriptor.ImplementationFactory?.Invoke(provider) is T;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static (ServiceCollection Services, ServiceProvider Provider) Build()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddEmptyDatabaseConfigViews();
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        return (services, services.BuildServiceProvider());
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}

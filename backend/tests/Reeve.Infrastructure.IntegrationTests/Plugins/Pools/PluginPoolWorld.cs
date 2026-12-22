using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

public sealed class PluginPoolWorld : IAsyncLifetime
{
    private readonly RecordedChanges changes = new();
    private ServiceProvider? provider;

    public Guid UserId { get; } = Guid.NewGuid();

    public Guid RepositoryId { get; } = Guid.NewGuid();

    public IServiceProvider Services => provider!;

    public async ValueTask InitializeAsync()
    {
        var databaseName = $"plugin_pools_{Guid.NewGuid():N}";
        await using (var db = await TestDbContextFactory.CreateAsync(databaseName))
        {
            db.Users.Add(new User(UserId, $"user_{UserId:N}", "Pool User", null, UserStatus.Active, false));
            await db.SaveChangesAsync();
        }

        provider = Compose(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName), changes);
        await provider.GetRequiredService<IClusterMigrationRunner>().MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (provider is not null)
        {
            await provider.DisposeAsync();
        }
    }

    public AsyncServiceScope Scope() => provider!.CreateAsyncScope();

    public async Task<IReadOnlyList<ConfigGroup>> AnnouncedAsync(Func<ReeveDbContext, Task> work)
    {
        changes.Groups.Clear();
        await using var scope = Scope();
        await work(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        return [.. changes.Groups];
    }

    private static ServiceProvider Compose(string connectionString, IConfigChanges changes)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = connectionString,
            ["REPLICA_ID"] = "pool-test",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime, StubLifetime>();
        var environment = new StubEnvironment();
        services.AddSingleton<IHostEnvironment>(environment);
        services.AddSingleton<Reeve.Application.Bootstrap.IRecoveryReplicaIdentity>(new Reeve.Application.Bootstrap.RecoveryReplicaIdentity("pool-test"));
        services.AddInfrastructure(configuration, environment);
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddSingleton(Substitute.For<IClusterBus>());
        services.AddSingleton(Substitute.For<IHelperDeviceRenameHandler>());
        services.AddClusterServices(configuration);
        services.AddSingleton(Substitute.For<IAuthorizationService>());
        services.AddSingleton(Substitute.For<ICurrentUserAccessor>());
        services.AddSingleton(Substitute.For<IWorkflowExecutionNotifier>());
        services.AddSingleton(Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>());
        services.AddScoped(_ => Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceRehomeAnnouncer>());
        services.AddScoped(_ => Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceExposureAnnouncer>());
        services.AddSingleton(changes);
        return services.BuildServiceProvider();
    }

    private sealed class RecordedChanges : IConfigChanges
    {
        public ConcurrentQueue<ConfigGroup> Groups { get; } = new();

        public Task PublishAsync(ConfigGroup group, CancellationToken ct)
        {
            Groups.Enqueue(group);
            return Task.CompletedTask;
        }
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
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

using System.Text.RegularExpressions;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Live;

[Collection("InfrastructureIntegration")]
public sealed partial class WatchedTablesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Every_table_a_group_reads_is_watched_for_that_group()
    {
        var name = $"watched_tables_{Guid.NewGuid():N}";
        await using var database = await TestDbContextFactory.CreateAsync(name);
        await using var workloads = WorkloadsTestContext.For(database);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        using var statements = new DatabaseStatements(database.Database.GetDbConnection().Database);
        await using var services = Groups(connectionString);
        await using var scope = services.CreateAsyncScope();
        DbContext[] contexts = [database, workloads, scope.ServiceProvider.GetRequiredService<WorkflowDbContext>()];
        var watches = contexts.Select(context => RawWriteSearch.For(context.Model)).ToList();

        using var all = new AssertionScope();
        foreach (var snapshot in services.GetServices<IConfigSnapshot>())
        {
            statements.Taken();
            await snapshot.ReloadAsync(CancellationToken.None);

            var read = statements.Taken().SelectMany(TablesOf).ToHashSet();
            read.Should().NotBeEmpty($"{snapshot.Group} reads the database");
            read.Where(table => !watches.Any(watch => watch.GroupsWrittenBy($"DELETE FROM {table}").Contains(snapshot.Group)))
                .Should().BeEmpty($"a write to a table that {snapshot.Group} reads has to be announced for it");
        }
    }

    [Fact]
    public async Task Each_write_of_what_a_device_detail_shows_of_the_device_reaches_the_device_state()
    {
        var name = $"watched_writes_{Guid.NewGuid():N}";
        await using var database = await TestDbContextFactory.CreateAsync(name);
        await using var workloads = WorkloadsTestContext.For(database);
        var device = AddDevice(database, "Hallway");
        var first = AddDevice(database, "First replacement");
        var second = AddDevice(database, "Second replacement");
        var retired = AddDevice(database, "Retired");
        retired.ReleaseReplacedSource(retired.Sources.Single().Id, first.Id, Now);
        await database.SaveChangesAsync();
        await using var services = Watched(TestDbContextFactory.ConnectionStringForTestDatabase(name));
        var view = services.GetRequiredService<IConfigView<DeviceState>>();
        await services.GetServices<IConfigSnapshot>().Single(snapshot => snapshot.Group == ConfigGroup.Devices)
            .ReloadAsync(CancellationToken.None);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var tracked = await db.LogicalDevices.SingleAsync(row => row.Id == device.Id);
        tracked.SetBasicTilePreferences(new BasicTilePreferences(visibility: BasicTileVisibility.Hidden), Now.AddMinutes(1));
        await db.SaveChangesAsync();
        view.Current.Devices[device.Id].BasicTilePreferences!.Visibility.Should().Be(BasicTileVisibility.Hidden);

        var excluded = true;
        await db.LogicalDevices.Where(row => row.Id == device.Id).ExecuteUpdateAsync(update => update.SetProperty(
            row => row.ExcludeFromAverageTemperature, row => row.ExcludeFromAverageTemperature || excluded));
        view.Current.Devices[device.Id].ExcludeFromAverageTemperature.Should().BeTrue();

        await db.LogicalDevices.Where(row => row.Id == retired.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ReplacedByDeviceId, second.Id));
        view.Current.Devices[retired.Id].ReplacedByDeviceId.Should().Be(second.Id);
    }

    [Fact]
    public async Task A_relabelled_presence_device_reaches_the_access_state()
    {
        var name = $"watched_relabel_{Guid.NewGuid():N}";
        await using var database = await TestDbContextFactory.CreateAsync(name);
        await using var workloads = WorkloadsTestContext.For(database);
        var device = AddDevice(database, "Phone");
        var userId = Guid.NewGuid();
        database.Users.Add(new User(userId, $"user-{userId:N}", "User", null, UserStatus.Active, false));
        database.UserPresenceDevices.Add(new UserPresenceDevice(device.Id, userId, DeviceKind.Phone, null));
        await database.SaveChangesAsync();
        await using var services = Watched(TestDbContextFactory.ConnectionStringForTestDatabase(name));
        var view = services.GetRequiredService<IConfigView<AccessState>>();
        await services.GetServices<IConfigSnapshot>().Single(snapshot => snapshot.Group == ConfigGroup.Access)
            .ReloadAsync(CancellationToken.None);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var presence = await db.UserPresenceDevices.SingleAsync();
        presence.Relabel(DeviceKind.Car, "Family car");
        await db.SaveChangesAsync();

        view.Current.LocationSubjectOf(device.Id).Should().Be(new DeviceLocationSubject(userId, DeviceKind.Car, "Family car"));
    }

    private static LogicalDevice AddDevice(ReeveDbContext db, string name)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, Guid.NewGuid().ToString("N"), "Light", "test", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", name, null, source, Now);
        db.LogicalDevices.Add(device);
        return device;
    }

    private static ServiceProvider Watched(string connectionString) => Groups(connectionString, services => services
        .AddSingleton(Substitute.For<IClusterBus>())
        .AddConfigurationWatch());

    private static ServiceProvider Groups(string connectionString, Action<IServiceCollection>? add = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PrimaryDatabase"] = connectionString })
            .Build());
        services.AddSingleton(new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider));
        services.AddSingleton(new OidcSettingsResolver(TestDbContextFactory.DataProtectionProvider, NullLogger.Instance, new KnownSecretRegistry()));
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<IManagedWorkloadSettings>(new ManagedWorkloadSettings(ProvidersManaged: false, OrchestratorManaged: false));
        services.AddSingleton(Substitute.For<IWorkloadOrchestratorSettingsRules>());
        services.AddSingleton<WorkloadSecretProtection>();
        services.AddDbContext<ReeveDbContext>(
            (provider, options) => options.UseNpgsql(connectionString).AddInterceptors(provider.GetServices<IInterceptor>()),
            optionsLifetime: ServiceLifetime.Singleton);
        services.AddSingleton(new WorkloadsStoreOptions());
        services.AddDbContext<WorkloadsDbContext>(options => options.UseNpgsql(connectionString));
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString))).AddPostgreSqlSchema();
        services.AddConfigurationCore().AddConfigurationGroups();
        add?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static IEnumerable<string> TablesOf(string sql) =>
        Reads().Matches(sql.Replace("\"", string.Empty)).Select(read => read.Groups["table"].Value);

    [GeneratedRegex(@"\b(?:from|join)\s+(?<table>[a-z_][\w.]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Reads();
}

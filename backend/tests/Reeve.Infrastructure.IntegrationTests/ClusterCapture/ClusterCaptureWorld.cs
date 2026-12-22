using System.Data.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Reeve.Workloads.Testing;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

public sealed class ClusterCaptureWorld : IAsyncLifetime
{
    private static readonly DateTimeOffset Moment = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly AppendFaults faults = new();
    private ServiceProvider? provider;

    public string ConnectionString { get; private set; } = null!;

    public Guid UserId { get; } = Guid.NewGuid();

    public Guid SecondUserId { get; } = Guid.NewGuid();

    public Guid RoleId { get; } = Guid.NewGuid();

    public Guid SecondRoleId { get; } = Guid.NewGuid();

    public Guid PermissionId { get; private set; }

    public Guid PluginInstanceId { get; } = Guid.NewGuid();

    public Guid DeviceId { get; } = Guid.NewGuid();

    public Guid SourceId { get; private set; }

    public Guid SceneId { get; } = Guid.NewGuid();

    public Guid WorkflowId { get; } = Guid.NewGuid();

    public Guid SecondWorkflowId { get; } = Guid.NewGuid();

    public Guid AutomationId { get; } = Guid.NewGuid();

    public Guid TriggerId { get; } = Guid.NewGuid();

    public Guid HelperId { get; } = Guid.NewGuid();

    public Guid MeterId { get; } = Guid.NewGuid();

    public Guid TokenId { get; } = Guid.NewGuid();

    public Guid EgressEntryId { get; } = Guid.NewGuid();

    public Guid IndexId { get; } = Guid.NewGuid();

    public Guid GrantRepositoryId { get; } = Guid.NewGuid();

    public string GrantTypeId { get; } = "capture-grant-type";

    public string AssignmentTypeId { get; } = "capture-assignment-type";

    public string InstallationTypeId { get; } = "capture-installation-type";

    public IServiceProvider Services => provider!;

    public async Task<bool> AppendFailsAsync(
        Func<IServiceProvider, Task> write, bool rollsBack = false, Func<IReadOnlyCollection<ChangeEntry>, bool>? onlyWhen = null)
    {
        faults.Armed = true;
        faults.RollsBack = rollsBack;
        faults.OnlyWhen = onlyWhen;
        try
        {
            await CapturedByServicesAsync(write);
            return false;
        }
        catch (Exception ex) when (IsInjected(ex))
        {
            return true;
        }
        finally
        {
            faults.Armed = false;
            faults.RollsBack = false;
            faults.OnlyWhen = null;
        }
    }

    private static bool IsInjected(Exception? ex) =>
        ex is not null
        && ((ex is InvalidOperationException && ex.Message.Contains("made to fail by the test", StringComparison.Ordinal)) || IsInjected(ex.InnerException));

    public async ValueTask InitializeAsync()
    {
        var databaseName = $"cluster_capture_{Guid.NewGuid():N}";
        await SeedAsync(databaseName);

        ConnectionString = TestDbContextFactory.ConnectionStringForTestDatabase(databaseName);
        provider = Compose(ConnectionString, faults);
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

    public async Task<IReadOnlyList<(string Type, string? Key)>> CapturedAsync(Func<ReeveDbContext, Task> work)
    {
        var before = await HighestSeqAsync();
        await using var scope = Scope();
        await work(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        return await EntriesAfterAsync(before);
    }

    public async Task<IReadOnlyList<(string Type, string? Key)>> CapturedByServicesAsync(Func<IServiceProvider, Task> work)
    {
        var before = await HighestSeqAsync();
        await using var scope = Scope();
        await work(scope.ServiceProvider);
        return await EntriesAfterAsync(before);
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public async Task<bool> ChangeLogLockIsFreeAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(5928220721301704519)", connection, transaction);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    public async Task<long> HighestSeqAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT coalesce(max(seq), 0) FROM reeve_cluster.change_log", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async Task<IReadOnlyList<(string Type, string? Key)>> EntriesAfterAsync(long seq)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT aggregate_type, aggregate_key FROM reeve_cluster.change_log WHERE seq > @seq ORDER BY seq", connection);
        command.Parameters.AddWithValue("seq", seq);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string, string?)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return rows;
    }

    private async Task SeedAsync(string databaseName)
    {
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        _ = db.Workloads();
        db.Users.Add(new User(UserId, $"user_{UserId:N}", "Capture User", null, UserStatus.Active, false));
        db.Users.Add(new User(SecondUserId, $"user_{SecondUserId:N}", "Second User", null, UserStatus.Active, false));
        db.Roles.Add(new Role(RoleId, $"Role {RoleId:N}", "Seeded", false));
        db.Roles.Add(new Role(SecondRoleId, $"Role {SecondRoleId:N}", "Seeded", false));
        db.PluginInstances.Add(new PluginInstance(PluginInstanceId, "capture-plugin", "Capture Plugin", true, Moment));
        await db.SaveChangesAsync();

        PermissionId = (await db.Permissions.AsNoTracking().FirstAsync()).Id;

        var source = new DeviceSource(PluginInstanceId, "seeded-source", "Light", null, Moment);
        SourceId = source.Id;
        db.LogicalDevices.Add(new LogicalDevice(DeviceId, "Light", "Lamp", null, source, Moment));
        db.Scenes.Add(new Scene(SceneId, "Evening", null, null, null, true, UserId, Moment));
        db.PersonalAccessTokens.Add(PersonalAccessToken.Create(
            TokenId, UserId, "seeded", new string('a', 64), "abcdefgh", Moment, null));
        db.Helpers.Add(new Helper(HelperId, HelperType.Boolean, $"helper_{HelperId:N}", "Helper", "false", "{}", null, UserId, Moment));
        db.UtilityMeters.Add(new UtilityMeter(
            MeterId, "Meter", UtilityType.Electricity, DeviceId, "power", "W", MeasurementKind.DeltaUsage,
            null, null, true, null, Moment));
        db.EgressAllowlistEntries.Add(new EgressAllowlistEntry(
            EgressEntryId, EgressAllowlistEntryKind.Host, "seeded.example.org", true, null, null, Moment, Moment));
        db.ResourceIndexes.Add(new ResourceIndex(
            IndexId, "Seeded index", "https://index.example.org/index.json", "main", 5, null, UserId, Moment));
        db.PluginGrants.Add(new PluginGrant(GrantRepositoryId, GrantTypeId, ["a"], [], [], Moment));
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), InstallationTypeId, "1.0.0", UserId, Moment));
        db.Add(new PluginPool("capture-pool", "Capture pool", "hash", Moment));
        db.Add(new PluginPool("capture-poolx", "Capture pool moved to", "hash", Moment));
        db.Add(new PluginPoolAssignment(AssignmentTypeId, "capture-pool", Moment));
        await db.SaveChangesAsync();

        await db.SeedWorkflowAsync(NewWorkflow(WorkflowId));
        await db.SeedWorkflowAsync(NewWorkflow(SecondWorkflowId));
        db.Automations.Add(new Automation(AutomationId, "Seeded", null, WorkflowId, null, true, false, UserId, Moment));
        await db.SaveChangesAsync();
        db.AutomationTriggers.Add(new AutomationTrigger(TriggerId, AutomationId, "manual", "{}", true, Moment));
        await db.SaveChangesAsync();
    }

    public Workflow NewWorkflow(Guid id) =>
        SeededWorkflow.New(id, $"Workflow {id:N}", null, SeededWorkflow.StartOnly, null, null, true, UserId, Moment);

    private static ServiceProvider Compose(string connectionString, AppendFaults faults)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = connectionString,
            ["REPLICA_ID"] = "capture-test",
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
        services.AddSingleton<Reeve.Application.Bootstrap.IRecoveryReplicaIdentity>(new Reeve.Application.Bootstrap.RecoveryReplicaIdentity("capture-test"));
        services.AddInfrastructure(configuration, environment);
        services.AddPermissivePluginGenerationGuard();
        services.AddSingleton<Reeve.Infrastructure.BackendCluster.IBackendReplicas>(new Reeve.Tests.Shared.FakeBackendReplicas());
        services.AddSingleton(Substitute.For<IClusterBus>());
        services.AddSingleton(Substitute.For<IHelperDeviceRenameHandler>());
        services.AddClusterCapture(configuration);
        services.AddSingleton(Substitute.For<IAuthorizationService>());
        services.AddSingleton(Substitute.For<ICurrentUserAccessor>());
        services.AddSingleton(Substitute.For<IWorkflowExecutionNotifier>());
        services.AddSingleton(Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>());
        services.AddScoped(_ => Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceRehomeAnnouncer>());
        services.AddScoped(_ => Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceExposureAnnouncer>());

        var real = services.Last(descriptor => descriptor.ServiceType == typeof(IChangeLog));
        services.Remove(real);
        services.AddSingleton<IChangeLog>(sp => new FaultableChangeLog((IChangeLog)real.ImplementationFactory!(sp), faults));
        return services.BuildServiceProvider();
    }

    private sealed class AppendFaults
    {
        public bool Armed { get; set; }

        public bool RollsBack { get; set; }

        public Func<IReadOnlyCollection<ChangeEntry>, bool>? OnlyWhen { get; set; }
    }

    private sealed class FaultableChangeLog(IChangeLog inner, AppendFaults faults) : IChangeLog
    {
        public async Task<long> AppendAsync(DbTransaction transaction, IReadOnlyCollection<ChangeEntry> entries, CancellationToken cancellationToken = default)
        {
            if (faults.Armed && (faults.OnlyWhen is null || faults.OnlyWhen(entries)))
            {
                faults.Armed = false;
                if (faults.RollsBack) await transaction.RollbackAsync(CancellationToken.None);
                throw new InvalidOperationException("The append was made to fail by the test.");
            }

            return await inner.AppendAsync(transaction, entries, cancellationToken);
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

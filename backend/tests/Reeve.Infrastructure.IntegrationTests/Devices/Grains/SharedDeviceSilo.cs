using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

internal static class SharedDeviceSilo
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly HashSet<Guid> Touched = [];
    private static BackendTestCluster? cluster;
    private static volatile string? current;

    public static async Task<GrainDeviceStates> UseAsync(
        SharedSiloDeviceStates caller, string connectionString, IEnumerable<Guid> logicalDeviceIds)
    {
        await Gate.WaitAsync();
        try
        {
            cluster ??= await StartAsync(connectionString);
            if (current != connectionString)
            {
                if (caller.Served == connectionString)
                {
                    throw new InvalidOperationException(
                        "The shared device silo has moved on from the database of an ended test and does not go back to it.");
                }

                await SwitchToAsync(connectionString);
            }

            caller.Served = connectionString;
            Touched.UnionWith(logicalDeviceIds);
            return States();
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task ResetAsync(string connectionString, IReadOnlyCollection<Guid> logicalDeviceIds)
    {
        GrainDeviceStates? states;
        await Gate.WaitAsync();
        try
        {
            states = cluster is not null && current == connectionString ? States() : null;
        }
        finally
        {
            Gate.Release();
        }

        if (states is not null)
        {
            await states.ResetAsync(logicalDeviceIds);
        }
    }

    public static UnwrittenDeviceStates Unwritten(string connectionString) =>
        cluster is null || current != connectionString ? UnwrittenDeviceStates.None : Writer().Unwritten();

    public static async Task FlushAsync()
    {
        if (cluster is null)
        {
            return;
        }

        try
        {
            await Writer().FlushAsync(CancellationToken.None);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
        }
    }

    public static async Task StopAsync()
    {
        if (cluster is { } running)
        {
            cluster = null;
            current = null;
            Touched.Clear();
            await running.DisposeAsync();
        }
    }

    private static async Task<BackendTestCluster> StartAsync(string connectionString)
    {
        current = connectionString;
        var started = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            PinnedStore = true,
            Services = services =>
            {
                services.AddScoped(_ => new ReeveDbContext(
                    new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(current!).UseTimescaleDb().Options));
                services.AddDeviceStateWriter();
                services.AddCommandLogWriter();
                services.AddDbContext<WorkflowDbContext>(
                    (_, options) => options.UseNpgsql(current!).UseWorkflowPostgreSqlSchema(),
                    ServiceLifetime.Scoped,
                    ServiceLifetime.Scoped);
                DeviceRows.AddRunStore(services);
            },
        });
        await started.AddSiloAsync();
        return started;
    }

    private static async Task SwitchToAsync(string connectionString)
    {
        try
        {
            await Writer().FlushAsync(CancellationToken.None);
        }
        catch (Exception)
        {
        }

        current = connectionString;
        Guid[] previous = [.. Touched];
        Touched.Clear();
        try
        {
            await States().ResetAsync(previous);
        }
        catch (Exception)
        {
        }
    }

    private static DeviceStateWriter Writer() => cluster!.Silos[0].Main.GetRequiredService<DeviceStateWriter>();

    private static GrainDeviceStates States() =>
        new(
            cluster!.Silos[0].Main.GetRequiredService<IBackendCluster>(), Writer(), cluster.Silos[0].Replicas,
            cluster.Silos[0].Main.GetRequiredService<IHostApplicationLifetime>());
}

internal sealed class SharedSiloDeviceStates(Func<string> connectionString) : ILiveDeviceStates
{
    public string? Served { get; set; }

    public async Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
        IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken)
    {
        var states = await SharedDeviceSilo.UseAsync(this, connectionString(), devices.Select(device => device.LogicalDeviceId));
        return await states.ReadAsync(devices, cancellationToken);
    }

    public async Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
        Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken)
    {
        var states = await SharedDeviceSilo.UseAsync(this, connectionString(), [logicalDeviceId]);
        return await states.ReportAsync(logicalDeviceId, reports, cancellationToken);
    }

    public UnwrittenDeviceStates Unwritten() => SharedDeviceSilo.Unwritten(connectionString());

    public async Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command)
    {
        var states = await SharedDeviceSilo.UseAsync(this, connectionString(), [logicalDeviceId]);
        await states.AcceptedAsync(logicalDeviceId, command);
    }

    public async Task FinishedAsync(Guid logicalDeviceId, FinishedDeviceCommand command)
    {
        var states = await SharedDeviceSilo.UseAsync(this, connectionString(), [logicalDeviceId]);
        await states.FinishedAsync(logicalDeviceId, command);
    }

    public async Task<IReadOnlyList<HeldSourceState>> AttachAsync(Guid logicalDeviceId, WaitingRun run)
    {
        var states = await SharedDeviceSilo.UseAsync(this, connectionString(), [logicalDeviceId]);
        return await states.AttachAsync(logicalDeviceId, run);
    }

    public async Task DetachAsync(Guid logicalDeviceId, Guid executionId, long waitSequence)
    {
        var states = await SharedDeviceSilo.UseAsync(this, connectionString(), [logicalDeviceId]);
        await states.DetachAsync(logicalDeviceId, executionId, waitSequence);
    }

    public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds) =>
        SharedDeviceSilo.ResetAsync(connectionString(), logicalDeviceIds);
}

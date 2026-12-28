using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains
{
    internal static class SharedDeviceSilo
    {
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static readonly HashSet<Guid> Touched = [];
        private static BackendTestCluster? cluster;
        private static volatile string? current;

        public static async Task<GrainDeviceStates> UseAsync(string connectionString, IEnumerable<Guid> logicalDeviceIds)
        {
            await Gate.WaitAsync();
            try
            {
                cluster ??= await StartAsync(connectionString);
                if (current != connectionString)
                {
                    await ForgetPreviousDatabaseAsync();
                    current = connectionString;
                }

                Touched.UnionWith(logicalDeviceIds);
                return States();
            }
            finally
            {
                Gate.Release();
            }
        }

        public static UnwrittenDeviceStates Unwritten(string connectionString) =>
            cluster is null || current != connectionString ? UnwrittenDeviceStates.None : Writer().Unwritten();

        public static async Task FlushAsync()
        {
            if (cluster is not null)
            {
                await Writer().FlushAsync(CancellationToken.None);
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
                },
            });
            await started.AddSiloAsync();
            return started;
        }

        private static async Task ForgetPreviousDatabaseAsync()
        {
            try
            {
                await Writer().FlushAsync(CancellationToken.None);
            }
            catch (Exception exception) when (exception is NpgsqlException or PostgresException)
            {
            }

            await States().ResetAsync([.. Touched]);
            Touched.Clear();
        }

        private static DeviceStateWriter Writer() => cluster!.Silos[0].Main.GetRequiredService<DeviceStateWriter>();

        private static GrainDeviceStates States() =>
            new(cluster!.Silos[0].Main.GetRequiredService<IBackendCluster>(), Writer());
    }

    internal sealed class SharedSiloDeviceStates(Func<string> connectionString) : ILiveDeviceStates
    {
        public async Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
            IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken)
        {
            var states = await SharedDeviceSilo.UseAsync(connectionString(), devices.Select(device => device.LogicalDeviceId));
            return await states.ReadAsync(devices, cancellationToken);
        }

        public async Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
            Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken)
        {
            var states = await SharedDeviceSilo.UseAsync(connectionString(), [logicalDeviceId]);
            return await states.ReportAsync(logicalDeviceId, reports, cancellationToken);
        }

        public UnwrittenDeviceStates Unwritten() => SharedDeviceSilo.Unwritten(connectionString());

        public async Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command)
        {
            var states = await SharedDeviceSilo.UseAsync(connectionString(), [logicalDeviceId]);
            await states.AcceptedAsync(logicalDeviceId, command);
        }

        public async Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds)
        {
            var states = await SharedDeviceSilo.UseAsync(connectionString(), logicalDeviceIds);
            await states.ResetAsync(logicalDeviceIds);
        }
    }
}

namespace Reeve.Tests.Shared
{
    internal static partial class IngestViewCaching
    {
        static partial void AddLiveDeviceStates(IServiceCollection services) =>
            services.TryAddSingleton<ILiveDeviceStates>(provider => new SharedSiloDeviceStates(() =>
            {
                using var scope = provider.CreateScope();
                return scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Database.GetConnectionString()!;
            }));
    }
}

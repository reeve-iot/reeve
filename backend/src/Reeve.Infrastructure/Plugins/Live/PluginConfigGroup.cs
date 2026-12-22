using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Plugins.Live;

public static class PluginConfigGroup
{
    public static IServiceCollection AddPluginConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<PluginRows, PluginConfig>(ConfigGroup.Plugins, LoadAsync, Build)
        .AddConfigReaction<PluginConfig>(TypesThenInstances)
        .AddConfigReaction<PluginConfig>(sp => OnChangeOf(config => config.Grants, Grants(sp)))
        .AddConfigReaction<PluginConfig>(sp => OnChangeOf(config => config.Pools, Pools(sp)))
        .AddConfigReaction<PluginConfig>(sp => OnChangeOf(config => config.Assignments, Assignments(sp)));

    internal static async Task<PluginRows> LoadAsync(ConfigurationRead read, CancellationToken cancellationToken)
    {
        await using var position = new NpgsqlCommand("SELECT (pg_current_wal_lsn() - '0/0'::pg_lsn)::bigint", read.Connection);
        var number = (long)(await position.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        var db = read.Db;
        return new PluginRows(
            number,
            await db.PluginInstances.OrderBy(instance => instance.Id)
                .Select(instance => new PluginInstanceRead(instance.Id, instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision))
                .ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.PluginPoolAssignments.OrderBy(assignment => assignment.PluginTypeId).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.PluginInstallations.OrderBy(installation => installation.Id).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.PluginUninstallTombstones
                .Where(tombstone => !db.PluginInstallations.Any(installation => installation.PluginTypeId == tombstone.TypeId))
                .OrderBy(tombstone => tombstone.TypeId)
                .Select(tombstone => new UninstalledPluginType(tombstone.TypeId, tombstone.UninstalledUtc))
                .ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.PluginGrants.OrderBy(grant => grant.Id).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.PluginPools.OrderBy(pool => pool.Id).ToListAsync(cancellationToken).ConfigureAwait(false));
    }

    internal static PluginConfig Build(PluginRows rows, PluginConfig? previous)
    {
        var built = new PluginConfig(
            rows.Number,
            PluginInstanceState.Build(
                rows.Instances.Select(row => (row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision)), previous?.Instances),
            PluginPoolAssignmentState.Build(rows.Assignments, previous?.Assignments),
            PluginTypeState.Build(
                rows.Installations, [.. rows.Uninstalled.Select(row => (row.TypeId, row.UninstalledUtc))], previous?.Types),
            PluginGrantState.Build(rows.Grants, previous?.Grants),
            PluginPoolState.Build(rows.Pools, previous?.Pools));
        return previous is not null && previous.HasContentOf(built) ? previous : built;
    }

    private static Func<PluginConfig, CancellationToken, Task> TypesThenInstances(IServiceProvider services)
    {
        var types = services.GetRequiredService<IPluginTypeCatchUp>();
        var instances = services.GetRequiredService<IPluginInstanceConvergence>();
        return (config, superseded) => EnsuringPooledInstancesAsync(services, async () =>
        {
            var typesSettled = await types.RunAsync(config, superseded).ConfigureAwait(false);
            return await instances.RunAsync(config, superseded).ConfigureAwait(false) && typesSettled;
        });
    }

    internal static Func<PluginConfig, CancellationToken, Task> Grants(IServiceProvider services)
    {
        var grants = services.GetRequiredService<IPluginGrantConvergence>();
        var matter = services.GetRequiredService<MatterBridgeStateSignal>();
        return (config, superseded) => EnsuringPooledInstancesAsync(services, () =>
        {
            matter.Raise();
            return grants.RunAsync(config, superseded);
        });
    }

    private static Func<PluginConfig, CancellationToken, Task> Pools(IServiceProvider services)
    {
        var clients = services.GetRequiredService<IPoolClientIntake>();
        return (_, _) =>
        {
            clients.Offer();
            return Task.CompletedTask;
        };
    }

    private static Func<PluginConfig, CancellationToken, Task> Assignments(IServiceProvider services)
    {
        var assignments = services.GetRequiredService<IPluginPoolAssignmentConvergence>();
        return (_, superseded) => EnsuringPooledInstancesAsync(services, () => assignments.RunAsync(superseded));
    }

    private static Func<PluginConfig, CancellationToken, Task> OnChangeOf<TPart>(
        Func<PluginConfig, TPart> partOf, Func<PluginConfig, CancellationToken, Task> work)
        where TPart : class
    {
        TPart? done = null;
        return async (config, superseded) =>
        {
            var part = partOf(config);
            if (ReferenceEquals(part, done))
            {
                return;
            }

            await work(config, superseded).ConfigureAwait(false);
            superseded.ThrowIfCancellationRequested();
            done = part;
        };
    }

    private static async Task EnsuringPooledInstancesAsync(IServiceProvider services, Func<Task<bool>> work)
    {
        PooledEnsureTrigger.Ask(services);
        try
        {
            if (!await work().ConfigureAwait(false))
            {
                throw new ConfigWorkUnfinishedException("A part of the plugin configuration is not in effect on this replica yet.");
            }
        }
        finally
        {
            PooledEnsureTrigger.Ask(services);
        }
    }
}

internal sealed record PluginInstanceRead(Guid Id, string PluginTypeId, bool IsEnabled, long ConfigRevision);

internal sealed record UninstalledPluginType(string TypeId, DateTimeOffset UninstalledUtc);

internal sealed record PluginRows(
    [property: JsonIgnore] long Number,
    IReadOnlyList<PluginInstanceRead> Instances,
    IReadOnlyList<PluginPoolAssignment> Assignments,
    IReadOnlyList<PluginInstallation> Installations,
    IReadOnlyList<UninstalledPluginType> Uninstalled,
    IReadOnlyList<PluginGrant> Grants,
    IReadOnlyList<PluginPool> Pools);

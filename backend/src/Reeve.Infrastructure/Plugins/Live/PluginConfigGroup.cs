using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Plugins.Live;

public static class PluginConfigGroup
{
    public static IServiceCollection AddPluginConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<PluginRows, PluginConfig>(ConfigGroup.Plugins, Parts, Build)
        .AddConfigReaction<PluginConfig>(Instances)
        .AddConfigReaction<PluginConfig>(sp => OnChangeOf(config => config.Grants, Grants(sp)))
        .AddConfigReaction<PluginConfig>(sp => OnChangeOf(config => config.Pools, Pools(sp)))
        .AddConfigReaction<PluginConfig>(sp => OnChangeOf(config => config.Assignments, Assignments(sp)));

    private static ConfigParts<ReeveDbContext, PluginRows> Parts { get; } = new(
        new PluginRows([], [], [], [], []),
        new([typeof(PluginInstance)], async (db, rows, ct) => rows with { Instances = await ReadInstancesAsync(db, ct).ConfigureAwait(false) }),
        new(
            [typeof(PluginPoolAssignment)],
            async (db, rows, ct) => rows with
            {
                Assignments = await db.PluginPoolAssignments.AsNoTracking().OrderBy(assignment => assignment.PluginTypeId)
                    .ToListAsync(ct).ConfigureAwait(false),
            }),
        new(
            [typeof(PluginInstallation)],
            async (db, rows, ct) => rows with
            {
                Installations = await db.PluginInstallations.AsNoTracking().OrderBy(installation => installation.Id)
                    .ToListAsync(ct).ConfigureAwait(false),
            }),
        new(
            [typeof(PluginGrant)],
            async (db, rows, ct) => rows with
            {
                Grants = await db.PluginGrants.AsNoTracking().OrderBy(grant => grant.Id).ToListAsync(ct).ConfigureAwait(false),
            }),
        new(
            [typeof(PluginPool)],
            async (db, rows, ct) => rows with
            {
                Pools = await db.PluginPools.AsNoTracking().OrderBy(pool => pool.Id).ToListAsync(ct).ConfigureAwait(false),
            }));

    internal static Task<PluginRows> LoadAsync(ConfigurationRead read, CancellationToken cancellationToken) =>
        Parts.ReadAsync(read.Db, null, null, cancellationToken);

    private static async Task<IReadOnlyList<PluginInstanceRead>> ReadInstancesAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        await db.PluginInstances.OrderBy(instance => instance.Id)
            .Select(instance => new PluginInstanceRead(
                instance.Id, instance.PluginTypeId, instance.IsEnabled, instance.ConfigRevision, instance.DisplayName))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    internal static PluginConfig Build(PluginRows rows, PluginConfig? previous)
    {
        var built = new PluginConfig(
            PluginInstanceState.Build(
                rows.Instances.Select(row => (row.Id, row.PluginTypeId, row.IsEnabled, row.ConfigRevision, row.DisplayName)),
                previous?.Instances),
            PluginPoolAssignmentState.Build(rows.Assignments, previous?.Assignments),
            PluginTypeState.Build(rows.Installations, previous?.Types),
            PluginGrantState.Build(rows.Grants, previous?.Grants),
            PluginPoolState.Build(rows.Pools, previous?.Pools));
        return previous is not null && previous.HasContentOf(built) ? previous : built;
    }

    private static Func<PluginConfig, CancellationToken, Task> Instances(IServiceProvider services)
    {
        var instances = services.GetRequiredService<IPluginInstanceConvergence>();
        return (config, superseded) => EnsuringPooledInstancesAsync(services, () => instances.RunAsync(config, superseded));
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

    internal static Func<PluginConfig, CancellationToken, Task> OnChangeOf<TPart>(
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

internal sealed record PluginInstanceRead(Guid Id, string PluginTypeId, bool IsEnabled, long ConfigRevision, string DisplayName);

internal sealed record PluginRows(
    IReadOnlyList<PluginInstanceRead> Instances,
    IReadOnlyList<PluginPoolAssignment> Assignments,
    IReadOnlyList<PluginInstallation> Installations,
    IReadOnlyList<PluginGrant> Grants,
    IReadOnlyList<PluginPool> Pools);

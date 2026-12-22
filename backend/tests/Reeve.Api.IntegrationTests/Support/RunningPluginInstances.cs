using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

internal sealed class RunningPluginInstances
{
    private readonly ConcurrentBag<(AddedRemotePlugins Host, Guid InstanceId, IReevePlugin Plugin)> running = [];

    public async Task RunAsync(IServiceProvider host, Guid instanceId)
    {
        var (pluginTypeId, plugin) = await CreateAsync(host, instanceId);
        await plugin.StartAsync(CancellationToken.None);
        Add(host, instanceId, pluginTypeId, plugin);
        await host.GetRequiredService<IPluginInstanceManager>().StartInstanceAsync(instanceId, CancellationToken.None);
    }

    public void Add(IServiceProvider host, Guid instanceId, string pluginTypeId, IReevePlugin plugin)
    {
        var added = host.GetRequiredService<AddedRemotePlugins>();
        added.Add(instanceId, pluginTypeId, plugin);
        running.Add((added, instanceId, plugin));
    }

    public async Task StopAllAsync()
    {
        while (running.TryTake(out var entry))
        {
            entry.Host.Remove(entry.InstanceId);
            await entry.Plugin.StopAsync(CancellationToken.None);
            await entry.Plugin.DisposeAsync();
        }
    }

    private static async Task<(string PluginTypeId, IReevePlugin Plugin)> CreateAsync(IServiceProvider host, Guid instanceId)
    {
        var manager = host.GetRequiredService<PluginInstanceManager>();
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var pluginTypeId = await db.PluginInstances
            .Where(instance => instance.Id == instanceId)
            .Select(instance => instance.PluginTypeId)
            .SingleAsync();
        var factory = host.GetRequiredService<PluginRegistry>().FindRegistered(pluginTypeId)!.Factory;
        var sensitive = factory.ConfigurationSchema.Where(field => field.Sensitive).Select(field => field.Name).ToArray();
        var config = await new PluginInstanceConfigReader(manager, instanceId, pluginTypeId).ReadAsync(factory, sensitive, CancellationToken.None);
        var (repositoryId, requested) = await PluginRequestedPermissionsResolver.ResolveAsync(
            db, pluginTypeId, PluginRequestedPermissionsResolver.WithoutInstallation(factory), CancellationToken.None);
        var services = await PluginInstanceStartInputs.CreateHostServicesAsync(
            manager, instanceId, pluginTypeId, repositoryId, requested,
            await manager.SystemUserResolver.GetSystemUserIdAsync(CancellationToken.None),
            manager.CreateEventSink(instanceId, pluginTypeId, host.GetRequiredService<DeviceIngestViewCache>()),
            manager.CreateIssueRegistry(instanceId, pluginTypeId),
            builtOn: null, config.Config, factory.ConfigurationSchema, CancellationToken.None);
        return (pluginTypeId, factory.Create(instanceId, config.Config, services));
    }
}

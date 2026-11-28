using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

public sealed class ArmedTriggers
{
    private static readonly string[] Watched = ["DeviceEvent", "CameraMotion"];
    private readonly ConcurrentDictionary<Guid, int> started = new();

    public bool IsArmed(Guid deviceId) => started.GetValueOrDefault(deviceId) > 0;

    public static void Install(IServiceCollection services)
    {
        services.TryAddSingleton<ArmedTriggers>();
        services.AddSingleton<ITriggerPluginRegistration>(provider => new Registration(provider));
    }

    private void Change(Guid deviceId, int by) => started.AddOrUpdate(deviceId, by, (_, count) => count + by);

    private sealed class Registration(IServiceProvider provider) : ITriggerPluginRegistration
    {
        public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories()
        {
            var armed = provider.GetRequiredService<ArmedTriggers>();
            return [.. ActivatorUtilities.CreateInstance<BuiltInAutomationPlugins>(provider).GetTriggerPluginFactories()
                .Where(factory => Watched.Contains(factory.TriggerTypeId, StringComparer.OrdinalIgnoreCase))
                .Select(factory => new WatchedFactory(factory, armed))];
        }
    }

    private sealed class WatchedFactory(ITriggerPluginFactory inner, ArmedTriggers armed) : ITriggerPluginFactory
    {
        public string TriggerTypeId => inner.TriggerTypeId;

        public string DisplayName => inner.DisplayName;

        public string Description => inner.Description;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => inner.ConfigurationSchema;

        public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema => inner.FirePayloadSchema;

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
            new WatchedPlugin(inner.Create(config), Guid.Parse(config["deviceId"]), armed);
    }

    private sealed class WatchedPlugin(ITriggerPlugin inner, Guid deviceId, ArmedTriggers armed) : ITriggerPlugin
    {
        private int running;

        public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            await inner.StartAsync(context, cancellationToken);
            if (Interlocked.Exchange(ref running, 1) == 0)
            {
                armed.Change(deviceId, 1);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Ended();
            return inner.StopAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Ended();
            return inner.DisposeAsync();
        }

        private void Ended()
        {
            if (Interlocked.Exchange(ref running, 0) == 1)
            {
                armed.Change(deviceId, -1);
            }
        }
    }
}

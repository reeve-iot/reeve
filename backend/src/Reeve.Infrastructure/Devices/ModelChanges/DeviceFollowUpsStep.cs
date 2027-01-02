using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceFollowUpsStep(IServiceScopeFactory scopes) : IMaintenanceStep
{
    public const string Name = "device-follow-ups";

    private static readonly (string Name, Func<IServiceProvider, CancellationToken, Task> Run)[] FollowUps =
    [
        ("automation holds", (services, stop) =>
            services.GetRequiredService<AutomationHoldSweep>().RunAsync(stop)),
        ("device alerts", (services, stop) =>
            services.GetRequiredService<BrokenDependencyAlerts>().ReconcileAsync(stop)),
        ("disabled-automation alerts", (services, stop) =>
            services.GetRequiredService<DisabledAutomationAlerts>().ReconcileAsync(stop)),
        ("stuck-collapse alerts", (services, stop) =>
            services.GetRequiredService<ICollapseStuckAlerts>().ReconcileAsync(stop)),
        ("removed-device reference alerts", (services, stop) =>
            services.GetRequiredService<MissingReferenceAlerts>().ReconcileAsync(stop)),
        ("sun-trigger location alert", (services, stop) =>
            services.GetRequiredService<SunTriggerLocationAlert>().ReconcileAsync(stop)),
        ("C# Script plugin alert", (services, stop) =>
            services.GetRequiredService<ScriptPluginAlert>().ReconcileAsync(stop)),
        ("called-workflow run policy alert", (services, stop) =>
            services.GetRequiredService<CalledRunPolicyAlert>().ReconcileAsync(stop)),
        ("helper reference alerts", (services, stop) =>
            services.GetRequiredService<HelperReferenceAlerts>().ReconcileAsync(stop)),
    ];

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var failed = new List<string>();
        var failures = new List<Exception>();
        foreach (var (name, run) in FollowUps)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await run(scope.ServiceProvider, stop).ConfigureAwait(false);
            }
            catch (Exception failure) when (!stop.IsCancellationRequested)
            {
                failed.Add(name);
                failures.Add(failure);
            }
        }

        return failures.Count == 0
            ? new StepOutcome.Done()
            : throw new AggregateException($"These device follow-ups failed: {string.Join(", ", failed)}.", failures);
    }
}

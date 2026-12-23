using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed class AutomationClockGrain(
    IApplicationScopes scopes,
    IApplicationClock applicationClock,
    ILogger<AutomationClockGrain> logger) : HomeSingletonGrain(applicationClock, logger), IAutomationClock
{
    public const string Schedules = "schedules";

    public static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan LongestWaitForPlugins = TimeSpan.FromMinutes(2);

    private readonly TimeProvider time = applicationClock.Time;
    private AutomationClock clock = null!;
    private HelperClock helpers = null!;
    private IConfigView<AutomationState> automations = null!;
    private IBackendReplicas replicas = null!;
    private DateTimeOffset startsWithoutPluginsAt;
    private bool waitsForPlugins = true;
    private bool waitsForAdapters;
    private CancellationToken hostStopping;
    private IReadOnlyList<ClockTrigger> triggers = [];
    private DateTimeOffset nextTick = DateTimeOffset.MinValue;
    private volatile bool automationsChanged;
    private volatile bool helpersAreStale = true;

    protected override async Task OnStartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        clock = scope.ServiceProvider.GetRequiredService<AutomationClock>();
        helpers = scope.ServiceProvider.GetRequiredService<HelperClock>();
        automations = scope.ServiceProvider.GetRequiredService<IConfigView<AutomationState>>();
        replicas = scope.ServiceProvider.GetRequiredService<IBackendReplicas>();
        startsWithoutPluginsAt = time.GetUtcNow() + LongestWaitForPlugins;
        waitsForAdapters = replicas.Active.Count == 1 && time.GetUtcNow() - replicas.Self.StartedAt < LongestWaitForPlugins;
        hostStopping = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        automations.Changed += OnAutomationsChanged;
        replicas.Changed += OnReplicasChanged;
    }

    protected override Task OnStoppingAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        automations.Changed -= OnAutomationsChanged;
        replicas.Changed -= OnReplicasChanged;
        return Task.CompletedTask;
    }

    protected override void Configure()
    {
        Every(Schedules, Step, RunSchedulesAsync);
        Every("stale helpers", Step, RefreshStaleHelpersAsync);
        if (helpers.Interval > TimeSpan.Zero)
        {
            Every("helpers that read the time", helpers.Interval, EnqueueClockDependentsAsync);
        }
    }

    private async Task RunSchedulesAsync(CancellationToken cancellationToken)
    {
        // A stopping replica refuses to start runs, so an occurrence whose mark it advanced would be lost.
        if (hostStopping.IsCancellationRequested || (!automationsChanged && time.GetUtcNow() < nextTick))
        {
            return;
        }

        // After a start of the only backend the plugins and their adapters come up last. A run started before them could
        // not command a device. A clock that moved here from a lost replica does not wait for the adapters: one of them may
        // need minutes to notice the loss, and the other automations must not wait for it.
        waitsForPlugins = waitsForPlugins && time.GetUtcNow() < startsWithoutPluginsAt && !await ArePluginsReadyAsync(cancellationToken);
        if (waitsForPlugins)
        {
            return;
        }

        automationsChanged = false;
        nextTick = DateTimeOffset.MinValue;
        var tick = await clock.TickAsync(triggers, cancellationToken);
        triggers = tick.Triggers;
        nextTick = time.GetUtcNow() + tick.Pause;
    }

    private async Task<bool> ArePluginsReadyAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        return await scope.ServiceProvider.GetRequiredService<IEnabledPlugins>().AreReadyAsync(waitsForAdapters, cancellationToken);
    }

    private Task EnqueueClockDependentsAsync(CancellationToken cancellationToken)
    {
        helpers.EnqueueClockDependents();
        return Task.CompletedTask;
    }

    private Task RefreshStaleHelpersAsync(CancellationToken cancellationToken)
    {
        if (!helpersAreStale)
        {
            return Task.CompletedTask;
        }

        helpersAreStale = false;
        var isEnqueued = false;
        try
        {
            isEnqueued = helpers.EnqueueAllWithDependencies();
        }
        finally
        {
            if (!isEnqueued)
            {
                helpersAreStale = true;
            }
        }

        return Task.CompletedTask;
    }

    private void OnAutomationsChanged() => automationsChanged = true;

    private void OnReplicasChanged() => helpersAreStale = true;
}

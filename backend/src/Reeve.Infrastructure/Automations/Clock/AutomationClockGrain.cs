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

    public const string StaleHelpers = "stale helpers";

    public static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan LongestWaitForPlugins = PluginStartWait.Longest;

    private readonly TimeProvider time = applicationClock.Time;
    private AutomationClock clock = null!;
    private HelperClock helpers = null!;
    private IConfigView<AutomationState> automations = null!;
    private IBackendReplicas replicas = null!;
    private DateTimeOffset startsWithoutPluginsAt;
    private bool waitsForPlugins = true;
    private CancellationToken hostStarted;
    private CancellationToken hostStopping;
    private ClockTick lastTick = ClockTick.NotRead;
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
        var host = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>();
        hostStarted = host.ApplicationStarted;
        hostStopping = host.ApplicationStopping;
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
        Every(StaleHelpers, Step, RefreshStaleHelpersAsync);
        if (helpers.Interval > TimeSpan.Zero)
        {
            Every("helpers that read the time", helpers.Interval, RequestClockDependentsAsync);
        }
    }

    private async Task RunSchedulesAsync(CancellationToken cancellationToken)
    {
        if (hostStopping.IsCancellationRequested || (!automationsChanged && time.GetUtcNow() < nextTick))
        {
            return;
        }

        waitsForPlugins = waitsForPlugins && time.GetUtcNow() < startsWithoutPluginsAt && !await ArePluginsReadyAsync(cancellationToken);
        if (waitsForPlugins)
        {
            return;
        }

        var changed = Interlocked.Exchange(ref automationsChanged, false);
        var last = lastTick with { IsCurrent = lastTick.IsCurrent && !changed };
        lastTick = last with { IsCurrent = false };
        nextTick = DateTimeOffset.MinValue;
        lastTick = await clock.TickAsync(last, cancellationToken);
        nextTick = time.GetUtcNow() + lastTick.Pause;
    }

    private async Task<bool> ArePluginsReadyAsync(CancellationToken cancellationToken)
    {
        var waitsForAdapters = PluginStartWait.IncludesAdapters(replicas, time.GetUtcNow());
        await using var scope = scopes.Open();
        return await scope.ServiceProvider.GetRequiredService<IEnabledPlugins>().AreReadyAsync(waitsForAdapters, cancellationToken);
    }

    private Task RequestClockDependentsAsync(CancellationToken cancellationToken) =>
        hostStarted.IsCancellationRequested ? helpers.RequestClockDependentsAsync(cancellationToken) : Task.CompletedTask;

    private async Task RefreshStaleHelpersAsync(CancellationToken cancellationToken)
    {
        if (!helpersAreStale || !hostStarted.IsCancellationRequested)
        {
            return;
        }

        helpersAreStale = false;
        var areRequested = false;
        try
        {
            areRequested = await helpers.RequestAllWithDependenciesAsync(cancellationToken);
        }
        finally
        {
            if (!areRequested)
            {
                helpersAreStale = true;
            }
        }
    }

    private void OnAutomationsChanged() => automationsChanged = true;

    private void OnReplicasChanged() => helpersAreStale = true;
}

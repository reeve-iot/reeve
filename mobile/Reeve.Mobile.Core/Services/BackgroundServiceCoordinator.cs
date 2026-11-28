using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Core.Services;

public sealed class BackgroundServiceCoordinator : IBackgroundServiceCoordinator, IDisposable
{
    private readonly ISettingsService settingsService;
    private readonly ILocationPermissionService locationPermissionService;
    private readonly ISessionService sessionService;
    private readonly IBackgroundServiceHost host;
    private readonly IBabyMonitorActivity babyMonitor;

    private readonly SemaphoreSlim gate = new(1, 1);
    private BackgroundJobs? applied;

    public BackgroundServiceCoordinator(
        ISettingsService settingsService,
        ILocationPermissionService locationPermissionService,
        ISessionService sessionService,
        IBackgroundServiceHost host,
        IBabyMonitorActivity babyMonitor)
    {
        this.settingsService = settingsService;
        this.locationPermissionService = locationPermissionService;
        this.sessionService = sessionService;
        this.host = host;
        this.babyMonitor = babyMonitor;

        sessionService.SessionChanged += OnSessionChanged;
        babyMonitor.LiveChanged += OnBabyMonitorChanged;
    }

    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            BackgroundJobs jobs;
            try
            {
                jobs = await EvaluateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"BackgroundServiceCoordinator: evaluation failed — {ex.Message}");
                return;
            }

            if ((applied == jobs || (applied is null && jobs == BackgroundJobs.None)) && host.Running == jobs)
            {
                applied = jobs;
                return;
            }

            try
            {
                host.Apply(jobs);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"BackgroundServiceCoordinator: host refused {jobs} — {ex.Message}");
                return;
            }

            applied = jobs;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        sessionService.SessionChanged -= OnSessionChanged;
        babyMonitor.LiveChanged -= OnBabyMonitorChanged;
    }

    private async Task<BackgroundJobs> EvaluateAsync(CancellationToken cancellationToken)
    {
        var jobs = babyMonitor.HasLiveSessions ? BackgroundJobs.BabyMonitor : BackgroundJobs.None;
        if (!sessionService.IsAuthenticated)
        {
            return jobs;
        }

        if (await settingsService.GetShareLocationEnabledAsync(cancellationToken).ConfigureAwait(false)
            && await locationPermissionService.HasFineLocationPermissionAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs |= BackgroundJobs.Location;
        }

        if (await settingsService.GetNotifyWhenClosedEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs |= BackgroundJobs.Delivery;
        }

        return jobs;
    }

    private void OnSessionChanged(object? sender, EventArgs e) => _ = ApplyAsync(CancellationToken.None);

    private void OnBabyMonitorChanged() => _ = ApplyAsync(CancellationToken.None);
}

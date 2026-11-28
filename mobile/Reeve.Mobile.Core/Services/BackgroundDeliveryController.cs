using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class BackgroundDeliveryController(
    ISettingsService settingsService,
    IBackgroundServiceCoordinator coordinator) : IBackgroundDeliveryController
{
    public Task ApplyAsync(CancellationToken cancellationToken) => coordinator.ApplyAsync(cancellationToken);

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        await settingsService.SetNotifyWhenClosedEnabledAsync(enabled, cancellationToken);
        await coordinator.ApplyAsync(cancellationToken);
    }
}

namespace Reeve.Mobile.Core.Abstractions;

public interface IBackgroundDeliveryController
{
    Task ApplyAsync(CancellationToken cancellationToken);

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken);
}

using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Alerts;

public sealed class CoalescingAlertRegistry(IServiceScopeFactory scopeFactory, AlertRaiseBuffer buffer) : IAlertRegistry
{
    public const string StoreKey = "alert-store";

    public async Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
    {
        var kind = AlertRaiseValidator.Validate(request, countDelta);
        cancellationToken.ThrowIfCancellationRequested();
        if (kind.HighRate) buffer.Add(request, countDelta);
        else await WriteAsync(request, countDelta, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
        CancellationToken cancellationToken = default) =>
        AfterFlush(fingerprint, (store, ct) => store.ClearAsync(fingerprint, now, unlessSeenAfter, ct), cancellationToken);

    public Task<bool> ClearRollAsync(string fingerprint, Guid intentId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        AfterFlush(fingerprint, (store, ct) => store.ClearRollAsync(fingerprint, intentId, now, ct), cancellationToken);

    public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        AfterFlush(fingerprint, (store, ct) => store.AcknowledgeAsync(fingerprint, userId, now, ct), cancellationToken);

    public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        AfterFlush(fingerprint, (store, ct) => store.SnoozeAsync(fingerprint, duration, userId, note, now, ct), cancellationToken);

    public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        AfterFlush(fingerprint, (store, ct) => store.SilenceAsync(fingerprint, userId, note, now, ct), cancellationToken);

    public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        AfterFlush(fingerprint, (store, ct) => store.RemoveSuppressionAsync(fingerprint, mode, now, ct), cancellationToken);

    public Task<int> FlushAsync(CancellationToken cancellationToken) => buffer.FlushAsync(WriteAsync, cancellationToken);

    private async Task WriteAsync(AlertRaiseRequest request, int countDelta, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredKeyedService<IAlertRegistry>(StoreKey).RaiseAsync(request, countDelta, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> AfterFlush(string fingerprint, Func<IAlertRegistry, CancellationToken, Task<bool>> action, CancellationToken cancellationToken)
    {
        await buffer.FlushFingerprintAsync(fingerprint, WriteAsync, cancellationToken).ConfigureAwait(false);
        await using var scope = scopeFactory.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredKeyedService<IAlertRegistry>(StoreKey), cancellationToken).ConfigureAwait(false);
    }
}

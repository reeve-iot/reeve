using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Dialogs;

[PreferLocalPlacement]
internal sealed partial class DialogGrain(
    IApplicationClock clock,
    IApplicationScopes scopes,
    ILogger<DialogGrain> logger) : Grain, IDialogGrain
{
    private static readonly TimeSpan CollectionSlack = TimeSpan.FromMinutes(1);

    private Dialog? dialog;
    private IGrainTimer? expiry;

    public Task Open(DialogOpening opening)
    {
        if (dialog is not null)
        {
            throw new InvalidOperationException($"The dialog '{this.GetPrimaryKeyString()}' is already open.");
        }

        dialog = new Dialog(opening, clock.Time);
        expiry = this.RegisterGrainTimer(
            ExpireAsync,
            new GrainTimerCreationOptions(opening.Lifetime, Timeout.InfiniteTimeSpan) { Interleave = true });
        KeepUntilExpiry(dialog);
        return Task.CompletedTask;
    }

    public Task<DialogTurn> Begin(Guid userId, TimeSpan bound)
    {
        if (dialog is null)
        {
            DeactivateOnIdle();
            return Task.FromResult(new DialogTurn(DialogAccess.Gone));
        }

        var turn = dialog.Begin(userId, bound);
        KeepUntilExpiry(dialog);
        return Task.FromResult(turn);
    }

    public Task<DialogView> Peek(Guid userId)
    {
        if (dialog is not null)
        {
            return Task.FromResult(dialog.Peek(userId));
        }

        DeactivateOnIdle();
        return Task.FromResult(new DialogView(DialogAccess.Gone));
    }

    public Task<bool> Save(string turnId, string stateJson)
    {
        if (dialog?.Save(turnId, stateJson) != true)
        {
            return Task.FromResult(false);
        }

        KeepUntilExpiry(dialog);
        return Task.FromResult(true);
    }

    public Task Release(string turnId)
    {
        if (dialog is null)
        {
            DeactivateOnIdle();
        }
        else
        {
            dialog.Release(turnId);
        }

        return Task.CompletedTask;
    }

    public Task<string?> End()
    {
        var ended = dialog;
        dialog = null;
        expiry?.Dispose();
        DeactivateOnIdle();
        return Task.FromResult(ended?.StateJson);
    }

    private void KeepUntilExpiry(Dialog open)
    {
        var remaining = open.ExpiresAt - clock.Time.GetUtcNow();
        expiry!.Change(remaining, Timeout.InfiniteTimeSpan);
        DelayDeactivation(remaining + CollectionSlack);
    }

    private async Task ExpireAsync(CancellationToken cancellationToken)
    {
        if (dialog is not { } expired)
        {
            return;
        }

        if (expired.ExpiresAt > clock.Time.GetUtcNow())
        {
            KeepUntilExpiry(expired);
            return;
        }

        dialog = null;
        var dialogId = this.GetPrimaryKeyString();
        try
        {
            await using var scope = scopes.Open();
            var handler = scope.ServiceProvider.GetServices<IExpiredDialogHandler>().SingleOrDefault(candidate => candidate.Kind == expired.Kind);
            if (handler is not null)
            {
                await handler.HandleAsync(dialogId, expired.StateJson, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            LogExpiryFailed(logger, exception, expired.Kind, dialogId);
        }

        DeactivateOnIdle();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The {Kind} dialog {DialogId} expired and could not be cleaned up.")]
    private static partial void LogExpiryFailed(ILogger logger, Exception exception, string kind, string dialogId);
}

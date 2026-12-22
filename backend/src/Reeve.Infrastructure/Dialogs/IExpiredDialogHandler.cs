namespace Reeve.Infrastructure.Dialogs;

public interface IExpiredDialogHandler
{
    string Kind { get; }

    Task HandleAsync(string dialogId, string stateJson, CancellationToken cancellationToken);
}

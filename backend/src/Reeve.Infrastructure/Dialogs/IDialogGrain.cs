using Orleans;

namespace Reeve.Infrastructure.Dialogs;

[Alias("reeve.dialogs.IDialogGrain")]
public interface IDialogGrain : IGrainWithStringKey
{
    [Alias("Open")]
    Task Open(DialogOpening opening);

    [Alias("Begin")]
    Task<DialogTurn> Begin(Guid userId, TimeSpan bound);

    [Alias("Peek")]
    Task<DialogView> Peek(Guid userId);

    [Alias("Save")]
    Task<bool> Save(string turnId, string stateJson);

    [Alias("Release")]
    Task Release(string turnId);

    [Alias("End")]
    Task<string?> End();
}

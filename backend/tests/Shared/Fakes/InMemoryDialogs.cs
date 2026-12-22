using System.Collections.Concurrent;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Dialogs;

namespace Reeve.Tests.Shared.Fakes;

internal sealed class InMemoryDialogs : IBackendCluster
{
    private readonly ConcurrentDictionary<string, InMemoryDialog> dialogs = new(StringComparer.Ordinal);

    public InMemoryDialogs(TimeProvider? time = null)
    {
        Grains.GetGrain<IDialogGrain>(Arg.Any<string>(), Arg.Any<string?>())
            .Returns(call => dialogs.GetOrAdd(call.ArgAt<string>(0), id => new InMemoryDialog(this, id, time ?? TimeProvider.System)));
    }

    public IGrainFactory Grains { get; } = Substitute.For<IGrainFactory>();

    public Exception? NextSaveFailure { get; set; }

    public Func<string, Task> BeforeSave { get; set; } = _ => Task.CompletedTask;

    public int Open => dialogs.Values.Count(dialog => dialog.StateJson is not null);

    public string? StateOf(string dialogId) => dialogs.GetValueOrDefault(dialogId)?.StateJson;

    public void Replace(string dialogId, string stateJson) => dialogs[dialogId].Replace(stateJson);

    private async Task SavingAsync(string dialogId)
    {
        if (NextSaveFailure is { } failure)
        {
            NextSaveFailure = null;
            throw failure;
        }

        await BeforeSave(dialogId);
    }

    private sealed class InMemoryDialog(InMemoryDialogs owner, string dialogId, TimeProvider time) : IDialogGrain
    {
        private readonly Lock gate = new();
        private Dialog? dialog;
        private Guid userId;

        public string? StateJson => dialog?.StateJson;

        public void Replace(string stateJson)
        {
            var turn = dialog!.Begin(userId, TimeSpan.FromMinutes(1));
            dialog.Save(turn.TurnId, stateJson);
        }

        public async Task Open(DialogOpening opening)
        {
            await owner.SavingAsync(dialogId);
            userId = opening.UserId;
            dialog = new Dialog(opening, time);
        }

        public Task<DialogTurn> Begin(Guid userId, TimeSpan bound)
        {
            lock (gate)
            {
                return Task.FromResult(dialog?.Begin(userId, bound) ?? new DialogTurn(DialogAccess.Gone));
            }
        }

        public Task<DialogView> Peek(Guid userId) =>
            Task.FromResult(dialog?.Peek(userId) ?? new DialogView(DialogAccess.Gone));

        public async Task<bool> Save(string turnId, string stateJson)
        {
            await owner.SavingAsync(dialogId);
            lock (gate)
            {
                return dialog?.Save(turnId, stateJson) == true;
            }
        }

        public Task Release(string turnId)
        {
            lock (gate)
            {
                dialog?.Release(turnId);
            }

            return Task.CompletedTask;
        }

        public Task<string?> End() => Task.FromResult(Interlocked.Exchange(ref dialog, null)?.StateJson);
    }
}

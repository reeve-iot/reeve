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
            .Returns(call => dialogs.GetOrAdd(call.ArgAt<string>(0), _ => new InMemoryDialog(time ?? TimeProvider.System)));
    }

    public IGrainFactory Grains { get; } = Substitute.For<IGrainFactory>();

    public string? StateOf(string dialogId) => dialogs.GetValueOrDefault(dialogId)?.StateJson;

    private sealed class InMemoryDialog(TimeProvider time) : IDialogGrain
    {
        private readonly Lock gate = new();
        private Dialog? dialog;

        public string? StateJson => dialog?.StateJson;

        public Task Open(DialogOpening opening)
        {
            dialog = new Dialog(opening, time);
            return Task.CompletedTask;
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

        public Task<bool> Save(string turnId, string stateJson)
        {
            lock (gate)
            {
                return Task.FromResult(dialog?.Save(turnId, stateJson) == true);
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

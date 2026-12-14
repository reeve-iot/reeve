using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class FakeFileLists : IPluginFileLists
{
    public const string EntryInBuild = "bin/Verified.dll";
    public const string Digest = "digest-of-the-build";

    private readonly Lock gate = new();
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task hold = Task.CompletedTask;
    private Exception? failure;
    private readonly List<string> asked = [];
    private int calls;

    public int Calls
    {
        get
        {
            lock (gate)
            {
                return calls;
            }
        }
    }

    public IReadOnlyList<string> Asked
    {
        get
        {
            lock (gate)
            {
                return [.. asked];
            }
        }
    }

    public Task Entered => entered.Task;

    public void HoldUntil(Task release)
    {
        lock (gate)
        {
            hold = release;
        }
    }

    public void Fail(PluginFilesUnreadableException exception)
    {
        lock (gate)
        {
            failure = exception;
        }
    }

    public void Recover()
    {
        lock (gate)
        {
            failure = null;
        }
    }

    public async ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        Task waiting;
        Exception? failing;
        lock (gate)
        {
            calls++;
            asked.Add(assemblyPath);
            waiting = hold;
            failing = failure;
        }

        entered.TrySetResult();
        await waiting.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (failing is not null)
        {
            throw failing;
        }

        return new PluginFileList(Digest, EntryInBuild, [new PluginListedFile(EntryInBuild, 1, "ab", assemblyPath)]);
    }
}

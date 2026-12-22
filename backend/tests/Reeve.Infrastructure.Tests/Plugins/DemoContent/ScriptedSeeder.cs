using System.Collections.Concurrent;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins.DemoContent;

internal sealed class ScriptedSeeder : IDemoContentSeeder
{
    private readonly BlockingCollection<SeedCall> calls = [];

    public async Task<DemoSeedResult> SeedAsync(DemoContentTarget target, CancellationToken cancellationToken)
    {
        var call = new SeedCall(target);
        calls.Add(call, CancellationToken.None);
        return await call.Result.Task.WaitAsync(cancellationToken);
    }

    public int Waiting => calls.Count;

    public async Task<SeedCall> NextAsync()
    {
        SeedCall? call = null;
        await Spin.UntilAsync(() => calls.TryTake(out call), because: "the seeder was not called");
        return call!;
    }
}

internal sealed record SeedCall(DemoContentTarget Target)
{
    public TaskCompletionSource<DemoSeedResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

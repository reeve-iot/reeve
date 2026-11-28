using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Cluster.Units;

internal sealed class OwnedJobRun<TJob> where TJob : class, IOwnedJob
{
    private readonly JobUnit<TJob> host;
    private readonly CancellationTokenSource stop = new();
    private readonly Task run;

    public OwnedJobRun(TJob job, TimeProvider time, string kind)
    {
        host = new JobUnit<TJob>(job, new HeldUnitKinds(), time, NullLogger<JobUnit<TJob>>.Instance);
        Context = new TestOwnedContext(kind);
        run = host.OnAcquiredAsync(Context, stop.Token);
    }

    public TestOwnedContext Context { get; }

    public async Task LoseAsync()
    {
        await stop.CancelAsync();
        await host.OnLostAsync(Context).WaitAsync(TimeSpan.FromSeconds(30));
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

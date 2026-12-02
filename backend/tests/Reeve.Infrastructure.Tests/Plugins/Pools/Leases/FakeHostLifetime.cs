using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class FakeHostLifetime : IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => stopping.Token;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void Stop() => stopping.Cancel();

    public void StopApplication() => Stop();

    public void Dispose() => stopping.Dispose();
}

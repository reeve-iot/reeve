using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed class SiloHostLifetime : IHostApplicationLifetime
{
    private CancellationTokenSource stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => Volatile.Read(ref stopping).Token;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void StopApplication() => Volatile.Read(ref stopping).Cancel();

    public void TakeBackStop() => Volatile.Write(ref stopping, new CancellationTokenSource());
}

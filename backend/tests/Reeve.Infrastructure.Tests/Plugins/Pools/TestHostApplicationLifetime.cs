using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class TestHostApplicationLifetime : IHostApplicationLifetime
{
    private readonly CancellationTokenSource stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => stopping.Token;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void StopApplication() => stopping.Cancel();

    public Task SignalStoppingAsync() => stopping.CancelAsync();
}

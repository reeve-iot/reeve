using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.Plugins;

public sealed class HostStartMoment(IHostApplicationLifetime lifetime, TimeProvider time) : IHostedService, IDisposable
{
    private long startedAtTicks;
    private CancellationTokenRegistration registration;

    public DateTimeOffset? At => Volatile.Read(ref startedAtTicks) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = lifetime.ApplicationStarted.Register(() =>
            Interlocked.CompareExchange(ref startedAtTicks, time.GetUtcNow().UtcTicks, 0));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => registration.Dispose();
}

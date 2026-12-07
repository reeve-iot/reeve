using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal interface IAppliedSnapshotRecoveryScope : IAsyncDisposable
{
    ReeveDbContext Db { get; }

    IChangeLog ChangeLog { get; }
}

internal sealed partial class AppliedSnapshotRecovery(
    Func<CancellationToken, Task<IAppliedSnapshotRecoveryScope>> open,
    IEnumerable<IAppliedSnapshotLoader> loaders,
    Func<AppliedSnapshotState?> state,
    TimeProvider time,
    ILogger<AppliedSnapshotRecovery> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan HintBackoff = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, DateTimeOffset> hinted = new(StringComparer.Ordinal);

    private readonly IAppliedSnapshotLoader[] loaders = loaders.ToArray();

    public static AppliedSnapshotRecovery Create(IServiceProvider services) => new(
        cancellationToken => Task.FromResult<IAppliedSnapshotRecoveryScope>(new ScopedRecovery(services.CreateAsyncScope())),
        services.GetServices<IAppliedSnapshotLoader>(),
        () => services.GetService<Reeve.Application.Generations.IConfigView<AppliedSnapshotState>>()?.TryGet(),
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<ILogger<AppliedSnapshotRecovery>>());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (loaders.Length == 0) return;
        using var timer = new PeriodicTimer(Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await PassAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("A pass of the applied snapshot recovery failed ({ExceptionType}); the next pass tries again.", exception.GetType().Name);
            }
        }
    }

    public async Task PassAsync(CancellationToken cancellationToken)
    {
        if (state() is not { } current) return;
        foreach (var installed in current.Features.Values.Where(item => item.Record is null && item.Unresolved.Count > 0))
        {
            var loader = loaders.FirstOrDefault(item => string.Equals(item.Feature, installed.Feature, StringComparison.Ordinal));
            if (loader is null) continue;
            var now = time.GetUtcNow();
            if (hinted.TryGetValue(installed.Feature, out var last) && now - last < HintBackoff) continue;
            await using var scope = await open(cancellationToken).ConfigureAwait(false);
            var row = await scope.Db.AppliedSnapshotVersions.AsNoTracking()
                .SingleOrDefaultAsync(version => version.Feature == installed.Feature && version.Version == installed.Version, cancellationToken)
                .ConfigureAwait(false);
            if (row is null) continue;
            var reloaded = await loader.LoadAsync(row.Version, row.Sha, row.Document, cancellationToken).ConfigureAwait(false);
            if (reloaded.Record is null) continue;
            await new AppliedSnapshotStore(scope.Db, scope.ChangeLog, time).HintAsync(installed.Feature, cancellationToken).ConfigureAwait(false);
            hinted[installed.Feature] = now;
            LogReferencesResolveAgain(logger, installed.Feature);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The references of the active snapshot of {Feature} resolve again; every replica is asked to install it.")]
    private static partial void LogReferencesResolveAgain(ILogger logger, string feature);

    private sealed class ScopedRecovery(AsyncServiceScope scope) : IAppliedSnapshotRecoveryScope
    {
        public ReeveDbContext Db { get; } = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        public IChangeLog ChangeLog { get; } = scope.ServiceProvider.GetRequiredService<IChangeLog>();

        public ValueTask DisposeAsync() => scope.DisposeAsync();
    }
}

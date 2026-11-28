using StackExchange.Redis;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class RedisCameraMotionReader(IConnectionMultiplexer redis) : ICameraMotionReader
{
    public async Task<IReadOnlySet<Guid>> ReadCountedAsync(IReadOnlyCollection<Guid> cameraIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (cameraIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var database = MotionRedis.Database(redis);
        var reads = cameraIds.Distinct().Select(id => (Camera: id, Value: database.StringGetAsync(MotionKeys.Run(id)))).ToArray();
        await Task.WhenAll(reads.Select(read => read.Value)).ConfigureAwait(false);
        return reads
            .Where(read => MotionStretchRecord.TryDecode(read.Value.Result, out var record) && record.Mode == MotionStretchMode.Counted)
            .Select(read => read.Camera)
            .ToHashSet();
    }
}

using Microsoft.EntityFrameworkCore;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class ViewerNegotiationStore(ReeveDbContext dbContext) : IViewerNegotiationStore
{
    private const int RecentAnswered = 5;

    public async Task AddAsync(ViewerNegotiationRecord record, CancellationToken cancellationToken)
    {
        var connected = record.Result == ViewerNegotiationResult.Connected;
        var failed = record.Result is ViewerNegotiationResult.FellBack or ViewerNegotiationResult.NoFallback;
        dbContext.MediaPlaneViewerNegotiations.Add(new MediaPlaneViewerNegotiation(
            Guid.NewGuid(),
            record.StartedAt,
            record.Answered,
            record.PlaneSrflx,
            record.PlanePublicHost,
            record.ViewerSrflx,
            ViewerNegotiationLabels.Network(record.ViewerNetwork),
            ViewerNegotiationLabels.Result(record.Result),
            connected ? ViewerNegotiationLabels.Pair(record.Pair) : null,
            failed ? record.IceConnected : null));
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MediaPlaneViewerStatsResponse> ReadStatsAsync(
        string window, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var rows = dbContext.MediaPlaneViewerNegotiations.AsNoTracking().Where(row => row.StartedAt >= since);

        var buckets = await rows
            .GroupBy(row => new { row.ViewerNetwork, row.Result, row.Pair })
            .Select(group => new
            {
                group.Key.ViewerNetwork,
                group.Key.Result,
                group.Key.Pair,
                Count = group.Count(),
                Answered = group.Count(row => row.Answered),
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var outside = await FailureShareAsync(
            rows.Where(row => row.Answered && row.ViewerNetwork == MediaPlaneViewerNegotiation.NetworkOutside),
            cancellationToken).ConfigureAwait(false);

        var noSrflx = await FailureShareAsync(
            rows.Where(row => row.Answered && !row.ViewerSrflx && (row.PlaneSrflx || row.PlanePublicHost)),
            cancellationToken).ConfigureAwait(false);

        return new MediaPlaneViewerStatsResponse(
            window,
            buckets.Sum(bucket => bucket.Count),
            buckets.Sum(bucket => bucket.Answered),
            buckets
                .OrderBy(bucket => bucket.ViewerNetwork, StringComparer.Ordinal)
                .ThenBy(bucket => bucket.Result, StringComparer.Ordinal)
                .ThenBy(bucket => bucket.Pair, StringComparer.Ordinal)
                .Select(bucket => new MediaPlaneViewerStatsBucket(
                    bucket.ViewerNetwork, bucket.Result, bucket.Pair, bucket.Count))
                .ToList(),
            outside,
            noSrflx);
    }

    public async Task<bool> PlaneHasNoOffLanAddressAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        var recent = await dbContext.MediaPlaneViewerNegotiations
            .AsNoTracking()
            .Where(row => row.Answered && row.StartedAt >= since)
            .OrderByDescending(row => row.StartedAt)
            .Take(RecentAnswered)
            .Select(row => row.PlaneSrflx || row.PlanePublicHost)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return recent.Count == RecentAnswered && recent.All(reachable => !reachable);
    }

    private static async Task<MediaPlaneViewerFailureShare> FailureShareAsync(
        IQueryable<MediaPlaneViewerNegotiation> answered, CancellationToken cancellationToken)
    {
        var counts = await answered
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Answered = group.Count(),
                FellBack = group.Count(row =>
                    row.Result == MediaPlaneViewerNegotiation.ResultFellBack && row.IceConnected == false),
                NoFallback = group.Count(row =>
                    row.Result == MediaPlaneViewerNegotiation.ResultNoFallback && row.IceConnected == false),
                Unreported = group.Count(row => row.Result == MediaPlaneViewerNegotiation.ResultUnreported),
            })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (counts is null)
        {
            return new MediaPlaneViewerFailureShare(0, 0, 0, 0, 0, null);
        }

        var failed = counts.FellBack + counts.NoFallback;
        return new MediaPlaneViewerFailureShare(
            counts.Answered, failed, counts.FellBack, counts.NoFallback, counts.Unreported,
            (double)failed / counts.Answered);
    }
}

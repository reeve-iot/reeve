using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;

public sealed class MediaPlaneReconciler(ReconcileDbContextFactory contexts) : IReconciler
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    public const string Type = "media_plane";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var row = await db.IntegrationSettings.AsNoTracking()
            .SingleOrDefaultAsync(setting => setting.IntegrationKey == "mediaPlane" && setting.SettingKey == "switches", cancellationToken);
        var state = row is null
            ? new StoredMediaPlaneSwitches(true, true, true)
            : JsonSerializer.Deserialize<StoredMediaPlaneSwitches>(row.ValueJson, SerializerOptions)
                ?? new StoredMediaPlaneSwitches(true, true, true);
        return new ReconcileResult(state);
    }
}

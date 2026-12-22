using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;

public static class MediaPlaneConfigGroup
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public static IServiceCollection AddMediaPlaneConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<StoredMediaPlaneSwitches, StoredMediaPlaneSwitches>(
            ConfigGroup.MediaPlane, (read, ct) => LoadAsync(read.Db, ct), (switches, _) => switches);

    internal static async Task<StoredMediaPlaneSwitches> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var stored = await db.IntegrationSettings.AsNoTracking()
            .Where(setting => setting.IntegrationKey == MediaPlaneSwitches.SettingsKey && setting.SettingKey == MediaPlaneSwitches.SettingName)
            .Select(setting => setting.ValueJson)
            .SingleOrDefaultAsync(cancellationToken);
        return (stored is null ? null : JsonSerializer.Deserialize<StoredMediaPlaneSwitches>(stored, SerializerOptions))
            ?? new StoredMediaPlaneSwitches(true, true, true);
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed record BabyMonitorProfileSnapshot(Guid Id, string Name, Guid? CameraDeviceId, IReadOnlyDictionary<Guid, string> Members, BabyMonitorRules Rules);

public sealed record BabyMonitorHousehold(bool Enabled, IReadOnlyList<BabyMonitorProfileSnapshot> Profiles);

public interface IBabyMonitorProfileSource
{
    Task<BabyMonitorHousehold> LoadAsync(CancellationToken ct);

    Task<BabyMonitorProfileSnapshot?> LoadAsync(Guid profileId, CancellationToken ct);
}

public sealed class BabyMonitorProfileSource(IServiceScopeFactory scopes, IOptions<BabyMonitorOptions> options) : IBabyMonitorProfileSource
{
    public async Task<BabyMonitorHousehold> LoadAsync(CancellationToken ct) => options.Value.Enabled
        ? new BabyMonitorHousehold(true, await ReadAsync(static profiles => profiles, ct))
        : new BabyMonitorHousehold(false, []);

    public async Task<BabyMonitorProfileSnapshot?> LoadAsync(Guid profileId, CancellationToken ct) => options.Value.Enabled
        ? (await ReadAsync(profiles => profiles.Where(profile => profile.Id == profileId), ct)).SingleOrDefault()
        : null;

    private async Task<BabyMonitorProfileSnapshot[]> ReadAsync(Func<IQueryable<BabyMonitorProfile>, IQueryable<BabyMonitorProfile>> wanted, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var profiles = await wanted(db.BabyMonitorProfiles.AsNoTracking()).Include(p => p.Members).ToListAsync(ct);
        var cameraIds = profiles.Where(p => p.CameraDeviceId.HasValue).Select(p => p.CameraDeviceId!.Value).Distinct().ToArray();
        var retired = cameraIds.Length == 0 ? [] : (await db.LogicalDevices.AsNoTracking().Where(d => cameraIds.Contains(d.Id) && d.RetiredAtUtc != null).Select(d => d.Id).ToListAsync(ct)).ToHashSet();
        var memberIds = profiles.SelectMany(p => p.Members).Select(m => m.UserId).Distinct().ToArray();
        var users = await db.Users.AsNoTracking().Where(u => memberIds.Contains(u.Id) && u.Status == UserStatus.Active).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        return profiles.Select(p => p.CameraDeviceId is { } camera && retired.Contains(camera)
            ? Snapshot(p, users, null, BabyMonitorRules.From(p) with { CameraDeviceId = null })
            : Snapshot(p, users, p.CameraDeviceId, BabyMonitorRules.From(p))).ToArray();
    }

    private static BabyMonitorProfileSnapshot Snapshot(BabyMonitorProfile p, IReadOnlyDictionary<Guid, string> users, Guid? camera, BabyMonitorRules rules) =>
        new(p.Id, p.Name, camera, p.Members.Where(m => users.ContainsKey(m.UserId)).ToDictionary(m => m.UserId, m => users[m.UserId]), rules);
}

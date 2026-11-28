using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed record BabyMonitorCameraRoute(Guid PluginInstanceId, string ExternalId);
public sealed record BabyMonitorMotionReading(bool Available, bool? Motion)
{
    public BabyMonitorCameraRoute? Route { get; init; }
    public bool OperatorStopped { get; init; }
}
public interface IBabyMonitorMotionReader { Task<IReadOnlyDictionary<Guid, BabyMonitorMotionReading>> ReadAsync(IReadOnlyCollection<Guid> cameraIds, CancellationToken ct); }
public sealed class BabyMonitorMotionReader(IServiceScopeFactory scopes, ICameraMotionReader gate, ILogger<BabyMonitorMotionReader> logger) : IBabyMonitorMotionReader
{
    private readonly RedisOutageWarning _outage = new(logger, "the baby monitor sees no camera motion until it answers.");

    public async Task<IReadOnlyDictionary<Guid, BabyMonitorMotionReading>> ReadAsync(IReadOnlyCollection<Guid> cameraIds, CancellationToken ct)
    {
        if (cameraIds.Count == 0) return new Dictionary<Guid, BabyMonitorMotionReading>();
        await using var scope = scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var counted = await ReadCountedAsync(cameraIds, ct);
        var devices = await db.LogicalDevices.AsNoTracking().Where(d => cameraIds.Contains(d.Id) && d.RetiredAtUtc == null).Include(d => d.Sources).ToListAsync(ct);
        var instanceIds = devices.SelectMany(d => d.Sources).Select(s => s.PluginInstanceId).Distinct().ToArray();
        Dictionary<Guid, bool> enabled = instanceIds.Length == 0 ? [] : await db.PluginInstances.AsNoTracking().Where(p => instanceIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.IsEnabled, ct);
        return devices.ToDictionary(d => d.Id, d =>
        {
            var source = d.Sources.SingleOrDefault(s => s.Id == d.ActiveSourceId);
            IEnumerable<DeviceSource> candidates = source is null ? d.Sources : [source];
            var stopped = !candidates.Any(s => enabled.GetValueOrDefault(s.PluginInstanceId));
            return new BabyMonitorMotionReading(d.Availability == DeviceAvailability.Online, counted?.Contains(d.Id))
            {
                Route = source is null ? null : new(source.PluginInstanceId, source.ExternalId), OperatorStopped = stopped
            };
        });
    }

    private async Task<IReadOnlySet<Guid>?> ReadCountedAsync(IReadOnlyCollection<Guid> cameraIds, CancellationToken ct)
    {
        try
        {
            var counted = await gate.ReadCountedAsync(cameraIds, ct);
            _outage.Succeeded();
            return counted;
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            _outage.Failed(ex);
            return null;
        }
    }
}
public sealed record BabyMonitorProfileSnapshot(Guid Id, string Name, Guid? CameraDeviceId, IReadOnlyDictionary<Guid,string> Members, BabyMonitorRules Rules);
public sealed record BabyMonitorHousehold(bool Enabled, IReadOnlyList<BabyMonitorProfileSnapshot> Profiles);
public interface IBabyMonitorProfileSource { Task<BabyMonitorHousehold> LoadAsync(CancellationToken ct); }
public sealed class BabyMonitorProfileSource(IServiceScopeFactory scopes, IOptions<BabyMonitorOptions> options) : IBabyMonitorProfileSource
{
    public async Task<BabyMonitorHousehold> LoadAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled) return new(false, []);
        await using var scope = scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var profiles = await db.BabyMonitorProfiles.AsNoTracking().Include(p => p.Members).ToListAsync(ct);
        var cameraIds = profiles.Where(p => p.CameraDeviceId.HasValue).Select(p => p.CameraDeviceId!.Value).Distinct().ToArray();
        var retired = cameraIds.Length == 0 ? [] : (await db.LogicalDevices.AsNoTracking().Where(d => cameraIds.Contains(d.Id) && d.RetiredAtUtc != null).Select(d => d.Id).ToListAsync(ct)).ToHashSet();
        var memberIds = profiles.SelectMany(p => p.Members).Select(m => m.UserId).Distinct().ToArray();
        var users = await db.Users.AsNoTracking().Where(u => memberIds.Contains(u.Id) && u.Status == UserStatus.Active).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        return new(true, profiles.Select(p => p.CameraDeviceId is { } camera && retired.Contains(camera)
            ? Snapshot(p, users, null, BabyMonitorRules.From(p) with { CameraDeviceId = null })
            : Snapshot(p, users, p.CameraDeviceId, BabyMonitorRules.From(p))).ToArray());
    }

    private static BabyMonitorProfileSnapshot Snapshot(BabyMonitorProfile p, IReadOnlyDictionary<Guid, string> users, Guid? camera, BabyMonitorRules rules) =>
        new(p.Id, p.Name, camera, p.Members.Where(m => users.ContainsKey(m.UserId)).ToDictionary(m => m.UserId, m => users[m.UserId]), rules);
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BabyMonitor.Reconciling;

public static class BabyMonitorConfigGroup
{
    public static IServiceCollection AddBabyMonitorConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<IReadOnlyList<BabyMonitorProfileSnapshot>, BabyMonitorHousehold>(
            ConfigGroup.BabyMonitor,
            (read, ct) => LoadAsync(read.Db, ct),
            sp =>
            {
                var enabled = sp.GetRequiredService<IOptions<BabyMonitorOptions>>().Value.Enabled;
                return (profiles, _) => new BabyMonitorHousehold(enabled ? profiles : []);
            });

    private static async Task<IReadOnlyList<BabyMonitorProfileSnapshot>> LoadAsync(ReeveDbContext db, CancellationToken ct)
    {
        var profiles = await db.BabyMonitorProfiles.OrderBy(profile => profile.Id).ToListAsync(ct);
        var retired = await db.LogicalDevices
            .Where(device => device.RetiredAtUtc != null && db.BabyMonitorProfiles.Any(profile => profile.CameraDeviceId == device.Id))
            .Select(device => device.Id)
            .ToHashSetAsync(ct);
        var members = await db.BabyMonitorProfileMembers
            .Join(
                db.Users.Where(user => user.Status == UserStatus.Active), member => member.UserId, user => user.Id,
                (member, user) => new { member.ProfileId, member.UserId, user.DisplayName })
            .OrderBy(member => member.ProfileId).ThenBy(member => member.UserId)
            .ToListAsync(ct);
        var membersOf = members.ToLookup(member => member.ProfileId);
        return
        [
            .. profiles.Select(profile =>
            {
                var camera = profile.CameraDeviceId is { } id && !retired.Contains(id) ? profile.CameraDeviceId : null;
                return new BabyMonitorProfileSnapshot(
                    profile.Id, profile.Name, camera, membersOf[profile.Id].ToDictionary(member => member.UserId, member => member.DisplayName),
                    BabyMonitorRules.From(profile) with { CameraDeviceId = camera });
            }),
        ];
    }
}

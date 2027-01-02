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

internal sealed record StoredProfile(Guid Id, string Name, Guid? CameraDeviceId, BabyMonitorRules Rules);

internal sealed record StoredProfileMember(Guid ProfileId, Guid UserId, string DisplayName);

internal sealed record BabyMonitorRows(List<StoredProfile> Profiles, List<StoredProfileMember> Members);

public static class BabyMonitorConfigGroup
{
    internal static ConfigParts<ReeveDbContext, BabyMonitorRows> Parts { get; } = new(
        new BabyMonitorRows([], []),
        new(
            [typeof(BabyMonitorProfile), typeof(LogicalDevice)],
            async (db, rows, ct) => rows with { Profiles = await ReadProfilesAsync(db, ct).ConfigureAwait(false) }),
        new(
            [typeof(BabyMonitorProfileMember), typeof(User)],
            async (db, rows, ct) => rows with { Members = await ReadMembersAsync(db, ct).ConfigureAwait(false) }));

    public static IServiceCollection AddBabyMonitorConfigGroup(this IServiceCollection services) =>
        services.AddPartedConfigSnapshot<ReeveDbContext, BabyMonitorRows, BabyMonitorHousehold>(
            ConfigGroup.BabyMonitor,
            Parts,
            read => read.Db,
            sp =>
            {
                var enabled = sp.GetRequiredService<IOptions<BabyMonitorOptions>>().Value.Enabled;
                return (rows, _) => new BabyMonitorHousehold(enabled ? Profiles(rows) : []);
            });

    private static IReadOnlyList<BabyMonitorProfileSnapshot> Profiles(BabyMonitorRows rows)
    {
        var membersOf = rows.Members.ToLookup(member => member.ProfileId);
        return
        [
            .. rows.Profiles.Select(profile => new BabyMonitorProfileSnapshot(
                profile.Id, profile.Name, profile.CameraDeviceId,
                membersOf[profile.Id].ToDictionary(member => member.UserId, member => member.DisplayName), profile.Rules)),
        ];
    }

    private static async Task<List<StoredProfile>> ReadProfilesAsync(ReeveDbContext db, CancellationToken ct)
    {
        var profiles = await db.BabyMonitorProfiles
            .OrderBy(profile => profile.Id)
            .Select(profile => new
            {
                Profile = profile,
                CameraRetired = db.LogicalDevices.Any(device => device.Id == profile.CameraDeviceId && device.RetiredAtUtc != null),
            })
            .ToListAsync(ct).ConfigureAwait(false);
        return
        [
            .. profiles.Select(row =>
            {
                var camera = row.CameraRetired ? null : row.Profile.CameraDeviceId;
                return new StoredProfile(
                    row.Profile.Id, row.Profile.Name, camera, BabyMonitorRules.From(row.Profile) with { CameraDeviceId = camera });
            }),
        ];
    }

    private static Task<List<StoredProfileMember>> ReadMembersAsync(ReeveDbContext db, CancellationToken ct) =>
        db.BabyMonitorProfileMembers
            .Join(
                db.Users.Where(user => user.Status == UserStatus.Active), member => member.UserId, user => user.Id,
                (member, user) => new { member.ProfileId, member.UserId, user.DisplayName })
            .OrderBy(member => member.ProfileId).ThenBy(member => member.UserId)
            .Select(member => new StoredProfileMember(member.ProfileId, member.UserId, member.DisplayName))
            .ToListAsync(ct);
}

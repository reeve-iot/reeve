using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Locations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Npgsql;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Persistence;

using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Locations;

public sealed class LocationService(
    ReeveDbContext dbContext,
    IDeviceRealtimeNotifier realtimeNotifier,
    InfrastructureDeviceStateFeed deviceStateFeed,
    IAutomationFires automationFires,
    IConfigView<AutomationState> automations,
    ISystemClock systemClock,
    IFeatureConfig<HomeConfig> homeConfig,
    ILogger<LocationService> logger,
    ILiveDeviceStates liveStates,
    ReeveReadDbContext? readDbContext = null) : ILocationService
{
    private const string PresenceKey = "presence";

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ReeveDbContext readDbContext = readDbContext ?? dbContext;
    private readonly IDeviceRealtimeNotifier realtimeNotifier = realtimeNotifier;
    private readonly InfrastructureDeviceStateFeed deviceStateFeed = deviceStateFeed;
    private readonly ISystemClock systemClock = systemClock;
    private readonly IFeatureConfig<HomeConfig> homeConfig = homeConfig;

    private const int MaxLocationHistoryLimit = 1000;

    private const int MaxFriendlyNameLength = 200;

    public async Task UpdateLocationAsync(Guid userId, Guid? accessTokenId, UpdateUserLocationRequest request, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;

        request = request with
        {
            RecordedAtUtc = LocationCaptureTime.Resolve(request.RecordedAtUtc, request.SentAtUtc, now),
        };

        request = request with { ReporterLabel = LocationReporter.ReporterLabelFor(request.ReporterLabel, accessTokenId) };

        var latitude = request.Latitude!.Value;
        var longitude = request.Longitude!.Value;

        var latestLocation = await GetLatestFixForReporterAsync(userId, request.DeviceKind, request.ReporterLabel, cancellationToken);

        var location = new UserLocation(
            Guid.NewGuid(),
            userId,
            latitude,
            longitude,
            request.Altitude,
            request.Accuracy,
            request.Speed,
            request.Heading,
            request.RecordedAtUtc,
            request.DeviceKind,
            request.ReporterLabel);

        dbContext.UserLocations.Add(location);

        if (latestLocation is not null && request.RecordedAtUtc < latestLocation.RecordedAtUtc)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        var enabledTriggers = automations.Current;

        var (pendingNotifications, reportStored) = await UpdateReporterPresenceAsync(userId, request, cancellationToken);
        cancellationToken = reportStored ? CancellationToken.None : cancellationToken;

        var crossings = await EvaluateGeofencesAsync(request, latestLocation, cancellationToken);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException presenceRace) when (presenceRace.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            if (!DropPresenceRowChanges())
            {
                throw;
            }

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        var won = await ClaimGeofenceCrossingsAsync(userId, crossings);

        foreach (var fire in GeofenceTriggers.FiresOf(enabledTriggers, userId, won, request.RecordedAtUtc))
        {
            automationFires.Enqueue(fire);
        }

        foreach (var notification in pendingNotifications)
        {
            await NotifyAsync(userId, notification);
        }
    }

    private async Task NotifyAsync(Guid userId, Func<Task> notification)
    {
        try
        {
            await notification();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The presence change of user {UserId} is stored, but it could not be announced.", userId);
        }
    }

    private async Task<(IReadOnlyCollection<Func<Task>> Notifications, bool ReportStored)> UpdateReporterPresenceAsync(Guid userId, UpdateUserLocationRequest request, CancellationToken cancellationToken)
    {
        var notifications = new List<Func<Task>>();
        var sourceId = LocationReporter.SourceId(request.DeviceKind, userId, request.ReporterLabel);

        var existingDevice = await dbContext.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Sources.Any(s => s.ExternalId == sourceId), cancellationToken);

        var now = systemClock.UtcNow;

        var (logicalDevice, createdInThisReport) = await ResolveReporterDeviceAsync(existingDevice, sourceId, userId, request, now, cancellationToken);

        cancellationToken = createdInThisReport ? CancellationToken.None : cancellationToken;

        var home = homeConfig.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Home));

        var (presenceValue, previousPresence) = await ReadPresenceAsync(home, logicalDevice, request, cancellationToken);

        JsonElement? presenceState = presenceValue is null ? null : JsonSerializer.SerializeToElement(new { presence = presenceValue });
        var stateJson = presenceState?.GetRawText();

        await ReportStateAsync(logicalDevice, stateJson, createdInThisReport, now, cancellationToken);

        if (presenceValue is not null && previousPresence != presenceValue)
        {
            dbContext.DeviceStateEvents.Add(new DeviceStateEvent(
                Guid.NewGuid(),
                logicalDevice.Id,
                now,
                PresenceKey,
                previousPresence,
                presenceValue,
                "location.service"));

            if (!createdInThisReport)
            {
                notifications.Add(() => realtimeNotifier.NotifyDeviceStateChangedAsync(
                    new DeviceStateChangedEvent(
                        logicalDevice.Id,
                        presenceState!.Value,
                        now,
                        now,
                        "fresh",
                        logicalDevice.DeviceType),
                    CancellationToken.None));
            }

            notifications.Add(() => deviceStateFeed.PublishAsync(
                new DeviceStateSnapshot(logicalDevice.Id, sourceId, stateJson!, now, SourceTimestampUtc: now),
                CancellationToken.None));
        }

        return (notifications, createdInThisReport);
    }

    private async Task ReportStateAsync(
        LogicalDevice device, string? presenceJson, bool createdInThisReport, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var activeSourceId = device.Sources.First(source => source.Id == device.ActiveSourceId).Id;
        if (presenceJson is null && !createdInThisReport && await HoldsStateAsync(device, activeSourceId, cancellationToken))
        {
            device.CurrentState?.MarkSeen(now);
            return;
        }

        var report = new DeviceReport(activeSourceId, presenceJson, null, now, null, presenceJson is null ? [] : [PresenceKey]);
        var answers = await liveStates.ReportAsync(device.Id, [report], cancellationToken);
        if (answers is not [DeviceReportAnswer.Accepted])
        {
            throw new InvalidOperationException(
                $"The presence state of device {device.Id} was not accepted, so the presence did not change. Send the location report again.");
        }
    }

    private async Task<bool> HoldsStateAsync(LogicalDevice device, Guid sourceId, CancellationToken cancellationToken)
    {
        var reading = await liveStates.ReadAsync([device.AsAsked()], cancellationToken);
        return reading[device.Id].Sources.Any(state => state.SourceId == sourceId);
    }

    private async Task<(LogicalDevice Device, bool CreatedInThisReport)> ResolveReporterDeviceAsync(
        LogicalDevice? logicalDevice,
        string sourceId,
        Guid userId,
        UpdateUserLocationRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (logicalDevice != null)
        {
            await ClaimPresenceRowAsync(logicalDevice.Id, userId, request, cancellationToken);
            return (logicalDevice, false);
        }

        var deviceDisplayName = await ReporterDeviceDisplayNameAsync(userId, request, cancellationToken);

        var source = new DeviceSource(
            SeedIds.SystemPluginInstanceId,
            sourceId,
            request.DeviceKind.ToString(),
            null,
            now);

        logicalDevice = new LogicalDevice(
            Guid.NewGuid(),
            request.DeviceKind.ToString(),
            deviceDisplayName,
            null,
            source,
            now);

        await ClaimPresenceRowAsync(logicalDevice.Id, userId, request, cancellationToken);
        dbContext.LogicalDevices.Add(logicalDevice);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return (logicalDevice, true);
        }
        catch (DbUpdateException insertRace) when (insertRace.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            dbContext.Entry(logicalDevice).State = EntityState.Detached;
            foreach (var addedSource in logicalDevice.Sources)
            {
                dbContext.Entry(addedSource).State = EntityState.Detached;
            }

            foreach (var entry in dbContext.ChangeTracker.Entries<UserPresenceDevice>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            logicalDevice = await dbContext.LogicalDevices
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .FirstOrDefaultAsync(d => d.Sources.Any(s => s.ExternalId == sourceId), cancellationToken);

            if (logicalDevice == null)
            {
                throw;
            }

            return (logicalDevice, false);
        }
    }

    private async Task<string> ReporterDeviceDisplayNameAsync(Guid userId, UpdateUserLocationRequest request, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users.FindAsync([userId], cancellationToken);
        var userDisplayName = user?.DisplayName ?? "User";
        var reporterName = LocationReporter.TokenOf(request.ReporterLabel) is { } tokenId
            ? await dbContext.PersonalAccessTokens
                .Where(token => token.Id == tokenId && token.UserId == userId)
                .Select(token => token.Name)
                .FirstOrDefaultAsync(cancellationToken) ?? request.ReporterLabel
            : request.ReporterLabel;
        var deviceDisplayName = string.IsNullOrWhiteSpace(request.DeviceName)
            ? string.IsNullOrEmpty(reporterName)
                ? $"{userDisplayName} {request.DeviceKind}"
                : $"{userDisplayName} {request.DeviceKind} ({reporterName})"
            : $"{userDisplayName} — {request.DeviceName.Trim()}";

        if (deviceDisplayName.Length > MaxFriendlyNameLength)
        {
            deviceDisplayName = deviceDisplayName[..MaxFriendlyNameLength];
        }

        return deviceDisplayName;
    }

    private async Task<(string? PresenceValue, string? PreviousPresence)> ReadPresenceAsync(
        HomeConfig home,
        LogicalDevice logicalDevice,
        UpdateUserLocationRequest request,
        CancellationToken cancellationToken)
    {
        if (home.Latitude is not { } homeLatitude || home.Longitude is not { } homeLongitude)
        {
            return (null, null);
        }

        var distance = CalculateDistance(request.Latitude!.Value, request.Longitude!.Value, homeLatitude, homeLongitude);
        var presenceValue = distance <= home.RadiusMeters ? "home" : "away";

        var previousPresence = await dbContext.DeviceStateEvents
            .Where(e => e.LogicalDeviceId == logicalDevice.Id && e.StateProperty == PresenceKey)
            .OrderByDescending(e => e.OccurredAtUtc)
            .ThenByDescending(e => e.Id)
            .Select(e => e.NewValue)
            .FirstOrDefaultAsync(cancellationToken);
        return (presenceValue, previousPresence);
    }

    private async Task<IReadOnlyCollection<GeofenceCrossing>> EvaluateGeofencesAsync(
        UpdateUserLocationRequest request,
        UserLocationResponse? latestLocation,
        CancellationToken cancellationToken)
    {
        var geofencesById = new Dictionary<Guid, Geofence>();

        foreach (var geofence in await GetCandidateGeofencesAsync(request.Latitude!.Value, request.Longitude!.Value, cancellationToken))
        {
            geofencesById[geofence.Id] = geofence;
        }

        if (latestLocation is not null &&
            (latestLocation.Latitude, latestLocation.Longitude) != (request.Latitude.Value, request.Longitude.Value))
        {
            foreach (var geofence in await GetCandidateGeofencesAsync(latestLocation.Latitude, latestLocation.Longitude, cancellationToken))
            {
                geofencesById[geofence.Id] = geofence;
            }
        }

        var crossings = new List<GeofenceCrossing>();

        foreach (var geofence in geofencesById.Values)
        {
            var currentDistance = CalculateDistance(request.Latitude.Value, request.Longitude.Value, geofence.Latitude, geofence.Longitude);
            var isCurrentlyIn = currentDistance <= geofence.RadiusMeters;

            if (latestLocation == null)
            {
                crossings.Add(new GeofenceCrossing(geofence.Id, isCurrentlyIn, IsResync: true));
                continue;
            }

            var previousDistance = CalculateDistance(latestLocation.Latitude, latestLocation.Longitude, geofence.Latitude, geofence.Longitude);
            var wasPreviouslyIn = previousDistance <= geofence.RadiusMeters;

            if (wasPreviouslyIn == isCurrentlyIn)
            {
                continue;
            }

            crossings.Add(new GeofenceCrossing(geofence.Id, isCurrentlyIn));
        }

        return crossings;
    }

    private sealed record GeofenceCrossing(Guid GeofenceId, bool IsInside, bool IsResync = false);

    private async Task<UserLocationResponse?> GetLatestFixForReporterAsync(
        Guid userId,
        DeviceKind deviceKind,
        string? reporterLabel,
        CancellationToken cancellationToken)
    {
        var query = dbContext.UserLocations
            .Where(l => l.UserId == userId && l.DeviceKind == deviceKind);

        query = string.IsNullOrEmpty(reporterLabel)
            ? query.Where(l => l.ReporterLabel == null || l.ReporterLabel == "")
            : query.Where(l => l.ReporterLabel == reporterLabel);

        var row = await query
            .OrderByDescending(l => l.RecordedAtUtc)
            .Select(l => new UserLocationResponse(
                l.UserId, l.Latitude, l.Longitude, l.Altitude, l.Accuracy, l.Speed, l.Heading,
                l.RecordedAtUtc, l.DeviceKind, l.ReporterLabel))
            .FirstOrDefaultAsync(cancellationToken);

        return row;
    }

    private bool DropPresenceRowChanges()
    {
        var changed = dbContext.ChangeTracker.Entries<UserPresenceDevice>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();
        foreach (var entry in changed)
        {
            entry.State = EntityState.Detached;
        }

        return changed.Count > 0;
    }

    private async Task ClaimPresenceRowAsync(Guid logicalDeviceId, Guid userId, UpdateUserLocationRequest request, CancellationToken cancellationToken)
    {
        var rows = await dbContext.UserPresenceDevices
            .Where(row => row.LogicalDeviceId == logicalDeviceId
                || (row.UserId == userId && row.DeviceKind == request.DeviceKind && row.ReporterLabel == request.ReporterLabel))
            .ToListAsync(cancellationToken);
        var own = rows.SingleOrDefault(row => row.LogicalDeviceId == logicalDeviceId);
        var holder = rows.SingleOrDefault(row => row.LogicalDeviceId != logicalDeviceId);

        if (own is not null && (own.UserId != userId || holder is null && own.DeviceKind == request.DeviceKind && own.ReporterLabel == request.ReporterLabel))
        {
            return;
        }

        if (holder is not null)
        {
            var ownSpelling = await HeldSpellingAsync(holder, cancellationToken);
            if (ownSpelling is null)
            {
                dbContext.UserPresenceDevices.Remove(holder);
            }
            else
            {
                holder.Relabel(holder.DeviceKind, ownSpelling);
            }
        }

        if (own is not null)
        {
            own.Relabel(request.DeviceKind, request.ReporterLabel);
            return;
        }

        if (holder is null && await CountLiveReportersAsync(userId, cancellationToken) >= LocationReporter.MaxPerUser)
        {
            throw new LocationReporterLimitException(LocationReporter.MaxPerUser);
        }

        dbContext.UserPresenceDevices.Add(new UserPresenceDevice(logicalDeviceId, userId, request.DeviceKind, request.ReporterLabel));
    }

    private async Task<string?> HeldSpellingAsync(UserPresenceDevice holder, CancellationToken cancellationToken)
    {
        var externalIds = await dbContext.DeviceSources
            .Where(source => source.LogicalDeviceId == holder.LogicalDeviceId)
            .Select(source => source.ExternalId)
            .ToListAsync(cancellationToken);
        foreach (var externalId in externalIds)
        {
            if (PresenceSourceIdParser.TryParse(externalId, out var parsed)
                && parsed.UserId == holder.UserId
                && parsed.DeviceKind == holder.DeviceKind
                && LocationReporter.NormaliseLabel(parsed.LabelSuffix) == holder.ReporterLabel
                && LocationReporter.SourceId(parsed.DeviceKind, parsed.UserId, parsed.LabelSuffix) != LocationReporter.SourceId(parsed.DeviceKind, parsed.UserId, holder.ReporterLabel))
            {
                return parsed.LabelSuffix;
            }
        }

        return null;
    }

    private async Task<int> CountLiveReportersAsync(Guid userId, CancellationToken cancellationToken)
    {
        var labels = await dbContext.UserPresenceDevices
            .Where(row => row.UserId == userId)
            .Select(row => row.ReporterLabel)
            .ToListAsync(cancellationToken);
        var tokenIds = labels.Select(LocationReporter.TokenOf).OfType<Guid>().ToList();
        if (labels.Count < LocationReporter.MaxPerUser || tokenIds.Count == 0)
        {
            return labels.Count;
        }

        var now = systemClock.UtcNow;
        var liveTokens = await dbContext.PersonalAccessTokens.CountAsync(
            token => token.UserId == userId
                && tokenIds.Contains(token.Id)
                && token.RevokedAtUtc == null
                && (token.ExpiresAtUtc == null || token.ExpiresAtUtc > now),
            cancellationToken);
        return labels.Count - tokenIds.Count + liveTokens;
    }

    private async Task<IReadOnlyCollection<ZoneCrossing>> ClaimGeofenceCrossingsAsync(
        Guid userId,
        IReadOnlyCollection<GeofenceCrossing> crossings)
    {
        if (crossings.Count == 0)
        {
            return [];
        }

        var stamp = systemClock.UtcNow;
        var won = new List<ZoneCrossing>();

        foreach (var crossing in crossings)
        {
            if (crossing.IsResync)
            {
                await dbContext.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO core.user_geofence_signals ("UserId", "GeofenceId", "IsInside", "LastEmittedAtUtc")
                    VALUES ({userId}, {crossing.GeofenceId}, {crossing.IsInside}, {stamp})
                    ON CONFLICT ("UserId", "GeofenceId") DO NOTHING
                    """,
                    CancellationToken.None);

                continue;
            }

            var claimed = await dbContext.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO core.user_geofence_signals ("UserId", "GeofenceId", "IsInside", "LastEmittedAtUtc")
                VALUES ({userId}, {crossing.GeofenceId}, {crossing.IsInside}, {stamp})
                ON CONFLICT ("UserId", "GeofenceId") DO UPDATE
                    SET "IsInside" = EXCLUDED."IsInside",
                        "LastEmittedAtUtc" = EXCLUDED."LastEmittedAtUtc"
                    WHERE core.user_geofence_signals."IsInside" <> EXCLUDED."IsInside"
                """,
                CancellationToken.None);

            if (claimed > 0)
            {
                won.Add(new ZoneCrossing(crossing.GeofenceId, crossing.IsInside));
            }
        }

        return won;
    }

    private Task<List<Geofence>> GetCandidateGeofencesAsync(
        double latitude,
        double longitude,
        CancellationToken cancellationToken)
    {
        return dbContext.Geofences
            .Where(g =>
                g.MinLatitude <= latitude &&
                g.MaxLatitude >= latitude &&
                g.MinLongitude <= longitude &&
                g.MaxLongitude >= longitude)
            .ToListAsync(cancellationToken);
    }

    private static double CalculateDistance(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371e3;
        var phi1 = lat1 * Math.PI / 180;
        var phi2 = lat2 * Math.PI / 180;
        var deltaPhi = (lat2 - lat1) * Math.PI / 180;
        var deltaLambda = (lon2 - lon1) * Math.PI / 180;

        var a = Math.Sin(deltaPhi / 2) * Math.Sin(deltaPhi / 2) +
                Math.Cos(phi1) * Math.Cos(phi2) *
                Math.Sin(deltaLambda / 2) * Math.Sin(deltaLambda / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));

        return R * c;
    }

    public async Task<IReadOnlyCollection<UserLocationResponse>> GetUserLocationsAsync(Guid userId, DateTimeOffset? from = null, DateTimeOffset? to = null, int limit = 100, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, MaxLocationHistoryLimit);
        reporterLabel = LocationReporter.NormaliseFilter(reporterLabel);

        var query = readDbContext.UserLocations
            .Where(l => l.UserId == userId);

        if (deviceKind.HasValue)
        {
            query = query.Where(l => l.DeviceKind == deviceKind.Value);
        }

        if (reporterLabel is not null)
        {
            query = reporterLabel.Length == 0
                ? query.Where(l => l.ReporterLabel == null || l.ReporterLabel == "")
                : query.Where(l => l.ReporterLabel == reporterLabel);
        }

        if (from.HasValue)
        {
            query = query.Where(l => l.RecordedAtUtc >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(l => l.RecordedAtUtc <= to.Value);
        }

        var rows = await query
            .OrderByDescending(l => l.RecordedAtUtc)
            .Take(limit)
            .Select(l => new UserLocationResponse(
                l.UserId,
                l.Latitude,
                l.Longitude,
                l.Altitude,
                l.Accuracy,
                l.Speed,
                l.Heading,
                l.RecordedAtUtc,
                l.DeviceKind,
                l.ReporterLabel))
            .ToListAsync(cancellationToken);

        return await AttachPresenceDevicesAsync(rows, cancellationToken);
    }

    public async Task<UserLocationResponse?> GetLatestUserLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default)
    {
        reporterLabel = LocationReporter.NormaliseFilter(reporterLabel);
        var query = readDbContext.UserLocations
            .Where(l => l.UserId == userId);

        if (deviceKind.HasValue)
        {
            query = query.Where(l => l.DeviceKind == deviceKind.Value);
        }

        if (reporterLabel is not null)
        {
            query = reporterLabel.Length == 0
                ? query.Where(l => l.ReporterLabel == null || l.ReporterLabel == "")
                : query.Where(l => l.ReporterLabel == reporterLabel);
        }

        var row = await query
            .OrderByDescending(l => l.RecordedAtUtc)
            .Select(l => new UserLocationResponse(
                l.UserId,
                l.Latitude,
                l.Longitude,
                l.Altitude,
                l.Accuracy,
                l.Speed,
                l.Heading,
                l.RecordedAtUtc,
                l.DeviceKind,
                l.ReporterLabel))
            .FirstOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : (await AttachPresenceDevicesAsync([row], cancellationToken)).Single();
    }

    public async Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        reporterLabel = LocationReporter.NormaliseFilter(reporterLabel);
        var reporters = dbContext.UserPresenceDevices.AsNoTracking();

        if (userId.HasValue)
        {
            reporters = reporters.Where(reporter => reporter.UserId == userId.Value);
        }

        if (deviceKind.HasValue)
        {
            reporters = reporters.Where(reporter => reporter.DeviceKind == deviceKind.Value);
        }

        if (reporterLabel is not null)
        {
            reporters = reporterLabel.Length == 0
                ? reporters.Where(reporter => reporter.ReporterLabel == null)
                : reporters.Where(reporter => reporter.ReporterLabel == reporterLabel);
        }

        var reporterRows = await reporters
            .Join(
                dbContext.LogicalDevices.AsNoTracking(),
                reporter => reporter.LogicalDeviceId,
                device => device.Id,
                (reporter, device) => new
                {
                    reporter.LogicalDeviceId,
                    reporter.UserId,
                    reporter.DeviceKind,
                    reporter.ReporterLabel,
                    device.FriendlyName,
                })
            .ToListAsync(cancellationToken);

        if (reporterRows.Count == 0)
        {
            return [];
        }

        var fixes = await reporterRows
            .Select(reporter => NewestFixOf(reporter.UserId, reporter.DeviceKind, reporter.ReporterLabel))
            .Aggregate(Queryable.Concat)
            .ToListAsync(cancellationToken);

        return reporterRows
            .Join(
                fixes,
                reporter => (reporter.UserId, reporter.DeviceKind, reporter.ReporterLabel),
                fix => (fix.UserId, fix.DeviceKind, fix.ReporterLabel),
                (reporter, fix) => new UserLocationResponse(
                    fix.UserId,
                    fix.Latitude,
                    fix.Longitude,
                    fix.Altitude,
                    fix.Accuracy,
                    fix.Speed,
                    fix.Heading,
                    fix.RecordedAtUtc,
                    fix.DeviceKind,
                    fix.ReporterLabel,
                    reporter.LogicalDeviceId,
                    reporter.FriendlyName))
            .ToList();
    }

    private IQueryable<UserLocation> NewestFixOf(Guid userId, DeviceKind deviceKind, string? reporterLabel) =>
        readDbContext.UserLocations
            .AsNoTracking()
            .Where(fix => fix.UserId == userId && fix.DeviceKind == deviceKind && fix.ReporterLabel == reporterLabel)
            .OrderByDescending(fix => fix.RecordedAtUtc)
            .Take(1);

    private async Task<IReadOnlyCollection<UserLocationResponse>> AttachPresenceDevicesAsync(
        IReadOnlyCollection<UserLocationResponse> fixes,
        CancellationToken cancellationToken)
    {
        if (fixes.Count == 0)
        {
            return fixes;
        }

        var userIds = fixes.Select(fix => fix.UserId).Distinct().ToList();

        var devices = await dbContext.UserPresenceDevices
            .AsNoTracking()
            .Where(presence => userIds.Contains(presence.UserId))
            .Join(
                dbContext.LogicalDevices.AsNoTracking(),
                presence => presence.LogicalDeviceId,
                device => device.Id,
                (presence, device) => new
                {
                    presence.UserId,
                    presence.DeviceKind,
                    presence.ReporterLabel,
                    device.Id,
                    device.FriendlyName,
                })
            .ToListAsync(cancellationToken);

        var bySubject = new Dictionary<(Guid, DeviceKind, string), (Guid Id, string FriendlyName)>();
        foreach (var row in devices)
        {
            bySubject[(row.UserId, row.DeviceKind, row.ReporterLabel ?? string.Empty)] = (row.Id, row.FriendlyName);
        }

        return fixes
            .Select(fix => bySubject.TryGetValue(
                (fix.UserId, fix.DeviceKind, fix.ReporterLabel ?? string.Empty), out var device)
                ? fix with { LogicalDeviceId = device.Id, DeviceLabel = device.FriendlyName }
                : fix)
            .ToList();
    }
}

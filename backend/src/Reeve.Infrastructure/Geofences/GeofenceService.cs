using Microsoft.EntityFrameworkCore;
using Reeve.Application.Geofences;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Geofences;

public sealed class GeofenceService(ReeveDbContext dbContext) : IGeofenceService
{
    private readonly ReeveDbContext dbContext = dbContext;

    public async Task<IReadOnlyCollection<GeofenceResponse>> GetGeofencesAsync(CancellationToken cancellationToken = default)
    {
        return await dbContext.Geofences
            .Select(g => new GeofenceResponse(
                g.Id,
                g.Name,
                g.Latitude,
                g.Longitude,
                g.RadiusMeters,
                g.UserId))
            .ToListAsync(cancellationToken);
    }

    public async Task<GeofenceResponse?> GetGeofenceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await dbContext.Geofences
            .Where(g => g.Id == id)
            .Select(g => new GeofenceResponse(
                g.Id,
                g.Name,
                g.Latitude,
                g.Longitude,
                g.RadiusMeters,
                g.UserId))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<GeofenceResponse> CreateGeofenceAsync(Guid creatorUserId, CreateGeofenceRequest request, CancellationToken cancellationToken = default)
    {
        var geofence = new Geofence(
            Guid.NewGuid(),
            request.Name,
            request.Latitude,
            request.Longitude,
            request.RadiusMeters,
            creatorUserId);

        dbContext.Geofences.Add(geofence);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new GeofenceResponse(
            geofence.Id,
            geofence.Name,
            geofence.Latitude,
            geofence.Longitude,
            geofence.RadiusMeters,
            geofence.UserId);
    }

    public async Task UpdateGeofenceAsync(Guid id, UpdateGeofenceRequest request, CancellationToken cancellationToken = default)
    {
        var geofence = await dbContext.Geofences
            .FirstOrDefaultAsync(g => g.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Geofence with ID {id} not found.");

        var movedOrResized = geofence.Latitude != request.Latitude
            || geofence.Longitude != request.Longitude
            || geofence.RadiusMeters != request.RadiusMeters;

        geofence.Update(request.Name, request.Latitude, request.Longitude, request.RadiusMeters);

        if (movedOrResized)
        {
            await DropDirectionLatchAsync(id, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteGeofenceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var geofence = await dbContext.Geofences
            .FirstOrDefaultAsync(g => g.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Geofence with ID {id} not found.");

        dbContext.Geofences.Remove(geofence);
        await DropDirectionLatchAsync(id, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private Task<int> DropDirectionLatchAsync(Guid geofenceId, CancellationToken cancellationToken) =>
        dbContext.UserGeofenceSignals
            .Where(row => row.GeofenceId == geofenceId)
            .ExecuteDeleteAsync(cancellationToken);
}

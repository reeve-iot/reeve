using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Contracts;
using Reeve.Infrastructure.Geofences;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.IntegrationTests;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Geofences;

[Collection("InfrastructureIntegration")]
public class GeofenceServiceTests
{
    private readonly ReeveDbContext _dbContext = TestDbContextFactory.Create(Guid.NewGuid().ToString());
    private readonly GeofenceService _service;
    private readonly Guid _userId = Guid.NewGuid();

    public GeofenceServiceTests()
    {
        _dbContext.SeedUser(_userId);
        _service = new GeofenceService(_dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
    }

    [Fact]
    public async Task CreateGeofenceAsync_ShouldCreateGeofence()
    {
        var request = new CreateGeofenceRequest("Home", 52.2297, 21.0122, 100);

        var result = await _service.CreateGeofenceAsync(_userId, request);

        result.Id.Should().NotBeEmpty();
        result.Name.Should().Be("Home");
        result.Latitude.Should().Be(52.2297);
        result.Longitude.Should().Be(21.0122);
        result.RadiusMeters.Should().Be(100);
        result.UserId.Should().Be(_userId);

        var dbGeofence = await _dbContext.Geofences.FindAsync(result.Id);
        dbGeofence.Should().NotBeNull();
        dbGeofence!.Name.Should().Be("Home");
    }

    [Fact]
    public async Task GetGeofencesAsync_ReturnsEveryGeofenceWhoeverCreatedIt()
    {
        await _service.CreateGeofenceAsync(_userId, new CreateGeofenceRequest("G1", 1, 1, 100));
        await _service.CreateGeofenceAsync(_userId, new CreateGeofenceRequest("G2", 2, 2, 200));

        var otherUserId = Guid.NewGuid();
        _dbContext.SeedUser(otherUserId);
        await _service.CreateGeofenceAsync(otherUserId, new CreateGeofenceRequest("Other", 3, 3, 300));

        var result = await _service.GetGeofencesAsync();

        result.Select(g => g.Name).Should().BeEquivalentTo("G1", "G2", "Other");
        (await _service.GetGeofenceAsync(result.Single(g => g.Name == "Other").Id)).Should().NotBeNull(
            "a geofence the caller did not create is still the household's to read");
    }

    [Fact]
    public async Task UpdateAndDelete_ReachAGeofenceItsCreatorIsNot_AndDropEveryMembersDirectionLatch()
    {
        var otherUserId = Guid.NewGuid();
        _dbContext.SeedUser(otherUserId);
        var created = await _service.CreateGeofenceAsync(otherUserId, new CreateGeofenceRequest("Shared", 1, 1, 100));
        _dbContext.UserGeofenceSignals.Add(new UserGeofenceSignal(_userId, created.Id, true, DateTimeOffset.UtcNow));
        _dbContext.UserGeofenceSignals.Add(new UserGeofenceSignal(otherUserId, created.Id, true, DateTimeOffset.UtcNow));
        await _dbContext.SaveChangesAsync();

        await _service.UpdateGeofenceAsync(created.Id, new UpdateGeofenceRequest("Shared", 5, 5, 100));

        (await _service.GetGeofenceAsync(created.Id))!.Latitude.Should().Be(5);
        (await _service.GetGeofenceAsync(created.Id))!.UserId.Should().Be(otherUserId, "the creator stays recorded");
        (await _dbContext.UserGeofenceSignals.Where(row => row.GeofenceId == created.Id).CountAsync())
            .Should().Be(0, "moving the zone invalidates every member's latch, not only the caller's");

        await _service.DeleteGeofenceAsync(created.Id);

        (await _service.GetGeofenceAsync(created.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_move_the_database_does_not_store_keeps_the_direction_latch()
    {
        var id = await CreateLatchedZoneAsync();
        await RefusingTrigger.RefuseAsync(_dbContext, "UPDATE", "core.geofences");

        await RefusingTrigger.ShouldBeRefusedAsync(
            () => _service.UpdateGeofenceAsync(id, new UpdateGeofenceRequest("Latched", 5, 5, 100)));

        (await _dbContext.UserGeofenceSignals.CountAsync(row => row.GeofenceId == id)).Should().Be(1);
    }

    [Fact]
    public async Task A_deletion_the_database_does_not_store_keeps_the_direction_latch()
    {
        var id = await CreateLatchedZoneAsync();
        await RefusingTrigger.RefuseAsync(_dbContext, "DELETE", "core.geofences");

        await RefusingTrigger.ShouldBeRefusedAsync(() => _service.DeleteGeofenceAsync(id));

        (await _dbContext.UserGeofenceSignals.CountAsync(row => row.GeofenceId == id)).Should().Be(1);
    }

    private async Task<Guid> CreateLatchedZoneAsync()
    {
        var created = await _service.CreateGeofenceAsync(_userId, new CreateGeofenceRequest("Latched", 1, 1, 100));
        _dbContext.UserGeofenceSignals.Add(new UserGeofenceSignal(_userId, created.Id, true, DateTimeOffset.UtcNow));
        await _dbContext.SaveChangesAsync();
        return created.Id;
    }

    [Fact]
    public async Task UpdateGeofenceAsync_ShouldUpdateGeofence()
    {
        var created = await _service.CreateGeofenceAsync(_userId, new CreateGeofenceRequest("Old", 1, 1, 100));
        var request = new UpdateGeofenceRequest("New", 2, 2, 200);

        await _service.UpdateGeofenceAsync(created.Id, request);

        var updated = await _service.GetGeofenceAsync(created.Id);
        updated!.Name.Should().Be("New");
        updated.Latitude.Should().Be(2);
        updated.RadiusMeters.Should().Be(200);
    }

    [Fact]
    public async Task DeleteGeofenceAsync_ShouldDeleteGeofence()
    {
        var created = await _service.CreateGeofenceAsync(_userId, new CreateGeofenceRequest("To Delete", 1, 1, 100));

        await _service.DeleteGeofenceAsync(created.Id);

        var result = await _service.GetGeofenceAsync(created.Id);
        result.Should().BeNull();
    }
}

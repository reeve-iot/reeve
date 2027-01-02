using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HomeLocationVisibilityTests
{
    private static readonly Guid ActorId = Guid.NewGuid();
    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
    private readonly ReeveDbContext dbContext = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public HomeLocationVisibilityTests()
    {
        var home = new Home(SeedIds.HomeId, "Cabin", DateTimeOffset.UtcNow);
        home.UpdateLocation(52.2297, 21.0122, 150);
        dbContext.Homes.Add(home);
        dbContext.SaveChanges();
    }

    [Fact]
    public async Task A_caller_without_a_location_permission_reads_the_home_without_its_coordinates()
    {
        Grant(PermissionCodes.DevicesView, PermissionCodes.DashboardsView);

        var home = await Service().GetHomeAsync(ActorId);

        (home.Name, home.Latitude, home.Longitude).Should().Be(("Cabin", (double?)null, (double?)null));
    }

    [Theory]
    [InlineData(PermissionCodes.LocationsView)]
    [InlineData(PermissionCodes.HomeManage)]
    public async Task A_caller_who_may_see_locations_reads_the_coordinates(string permission)
    {
        Grant(PermissionCodes.DevicesView, permission);

        var home = await Service().GetHomeAsync(ActorId);

        (home.Latitude, home.Longitude).Should().Be(((double?)52.2297, (double?)21.0122));
    }

    [Fact]
    public async Task A_caller_without_a_location_permission_still_learns_that_the_home_has_a_location()
    {
        Grant(PermissionCodes.AutomationsManage);

        var home = await Service().GetHomeAsync(ActorId);

        (home.HasLocation, home.Latitude).Should().Be((true, (double?)null));
    }

    [Fact]
    public async Task A_home_without_coordinates_says_it_has_no_location()
    {
        dbContext.Homes.Remove(await dbContext.Homes.SingleAsync());
        await dbContext.SaveChangesAsync();
        dbContext.Homes.Add(new Home(SeedIds.HomeId, "Cabin", DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
        Grant(PermissionCodes.HomeManage);

        var home = await Service().GetHomeAsync(ActorId);

        home.HasLocation.Should().BeFalse();
    }

    private void Grant(params string[] permissions) =>
        authorization.GetPermissionCodesAsync(ActorId, Arg.Any<CancellationToken>()).Returns((IReadOnlyCollection<string>)permissions);

    private HouseholdService Service() => new(
        dbContext,
        NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authorization, Substitute.For<ISystemClock>(), Options.Create(new BabyMonitorOptions()),
        HomeConfigs.Over(dbContext),
        Substitute.For<ICurrentUserAccessor>(),
        new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));
}

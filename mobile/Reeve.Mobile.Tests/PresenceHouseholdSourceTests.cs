using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class PresenceHouseholdSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_member_with_locations_view_and_no_roster_permission_sees_the_household_named_by_handsets()
    {
        var taylor = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            UsersHandler = _ => throw new InvalidOperationException("The roster needs users.manage."),
            LatestUserLocationsHandler = _ => Task.FromResult<IReadOnlyCollection<UserLocationResponse>>(
            [
                Handset(taylor, Now.AddMinutes(-10), "Taylor — Old phone"),
                Handset(taylor, Now.AddMinutes(-1), "Taylor — Pixel 9"),
            ]),
        };

        var household = await PresenceHouseholdSource.LoadAsync(api, ["devices.view", "locations.view"], _ => { }, CancellationToken.None);

        var member = household.Should().ContainSingle().Subject;
        member.Name.Should().Be("Taylor");
        (await member.FetchLatest()).RecordedAtUtc.Should().Be(Now.AddMinutes(-1), "the widget shows a person's freshest handset");
    }

    [Fact]
    public async Task A_member_with_neither_location_permission_is_not_offered_the_household_even_with_the_roster_permission()
    {
        var api = new FakeReeveApiClient
        {
            UsersHandler = _ => throw new InvalidOperationException("The household is not read without a location permission."),
            LatestUserLocationsHandler = _ => throw new InvalidOperationException("users/latest would 403."),
        };

        var household = await PresenceHouseholdSource.LoadAsync(api, ["devices.view", "users.manage"], _ => { }, CancellationToken.None);

        household.Should().BeNull();
    }

    [Fact]
    public async Task A_roster_holder_lists_every_member_including_those_who_share_nothing()
    {
        var sharing = Guid.NewGuid();
        var silent = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>(
            [
                new AdminUserResponse(sharing, "robin", "Robin", null, "Active", false, true, [], [], []),
                new AdminUserResponse(silent, "sam", "Sam", null, "Active", false, true, [], [], []),
            ]),
            LatestUserLocationsHandler = _ => throw new InvalidOperationException("The roster already names everyone."),
        };

        var household = await PresenceHouseholdSource.LoadAsync(api, ["locations.view", "users.manage"], _ => { }, CancellationToken.None);

        household!.Select(member => member.Name).Should().Equal("Robin", "Sam");
    }

    [Fact]
    public async Task A_refused_roster_still_lists_the_people_who_share()
    {
        var robin = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            UsersHandler = _ => throw new Reeve.Mobile.Core.Services.ApiException(403, "Forbidden"),
            LatestUserLocationsHandler = _ => Task.FromResult<IReadOnlyCollection<UserLocationResponse>>([Handset(robin, Now, "Robin — Pixel 8")]),
        };

        var household = await PresenceHouseholdSource.LoadAsync(api, ["home.manage", "users.manage"], _ => { }, CancellationToken.None);

        household.Should().ContainSingle().Which.Name.Should().Be("Robin");
    }

    [Fact]
    public async Task A_household_that_cannot_be_loaded_degrades_to_the_signed_in_user_alone()
    {
        var api = new FakeReeveApiClient
        {
            LatestUserLocationsHandler = _ => throw new HttpRequestException("offline"),
        };

        var household = await PresenceHouseholdSource.LoadAsync(api, ["locations.view"], _ => { }, CancellationToken.None);

        household.Should().BeNull();
    }

    private static UserLocationResponse Handset(Guid userId, DateTimeOffset recordedAt, string label) =>
        new(userId, 52.0, 21.0, null, null, null, null, recordedAt, DeviceKind.Phone, label.ToLowerInvariant(), Guid.NewGuid(), label);
}

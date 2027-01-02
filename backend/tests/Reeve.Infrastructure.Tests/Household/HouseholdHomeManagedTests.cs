using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HouseholdHomeManagedTests
{
    private const string NeverOpened = "Host=localhost;Port=1;Database=never-opened;Username=none;Password=none";
    private static readonly HomeConfig Home = new("Home", 52.2, 21.0, 100, "Europe/Warsaw", null, null);
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();

    private HouseholdService Service(IFeatureConfig<HomeConfig> homeConfig) => new(
        new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(NeverOpened).Options),
        NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
        _authorization, Substitute.For<ISystemClock>(), Options.Create(new BabyMonitorOptions()),
        homeConfig, Substitute.For<ICurrentUserAccessor>(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(NeverOpened).Options)));

    [Fact]
    public async Task Changing_the_settings_of_a_managed_home_is_refused()
    {
        var request = new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100);

        var act = () => Service(HomeConfigs.Managed(Home)).UpdateHomeSettingsAsync(Guid.NewGuid(), request, CancellationToken.None);

        (await act.Should().ThrowAsync<FeatureManagedException>()).Which.Feature.Should().Be(FeatureKeys.Home);
    }

    [Fact]
    public async Task Changing_the_location_of_a_managed_home_is_refused()
    {
        var request = new UpdateHomeLocationRequest(52.2, 21.0, 100);

        var act = () => Service(HomeConfigs.Managed(Home)).UpdateHomeLocationAsync(Guid.NewGuid(), request, CancellationToken.None);

        await act.Should().ThrowAsync<FeatureManagedException>();
    }

    [Fact]
    public async Task A_caller_without_home_manage_is_refused_for_the_permission_before_the_managed_check()
    {
        _authorization.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("no")));
        var request = new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100);

        var act = () => Service(HomeConfigs.Managed(Home)).UpdateHomeSettingsAsync(Guid.NewGuid(), request, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }
}

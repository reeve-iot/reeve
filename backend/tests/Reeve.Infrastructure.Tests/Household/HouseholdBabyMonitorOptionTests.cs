using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Household;

public sealed class HouseholdBabyMonitorOptionTests
{
    private const string NeverOpened = "Host=localhost;Port=1;Database=never-opened;Username=none;Password=none";
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();

    private HouseholdService Service(bool optionEnabled) => new(
        new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(NeverOpened).Options),
        NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
        _authorization, Substitute.For<ISystemClock>(), Options.Create(new BabyMonitorOptions { Enabled = optionEnabled }),
        HomeConfigs.Default, Substitute.For<ICurrentUserAccessor>(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(NeverOpened).Options)));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_value_that_differs_from_the_deployment_option_is_refused_before_the_home_is_read(bool optionEnabled, bool requested)
    {
        var request = new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100) { BabyMonitorEnabled = requested };

        var act = () => Service(optionEnabled).UpdateHomeSettingsAsync(Guid.NewGuid(), request, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).WithMessage("*BabyMonitor:Enabled*");
    }

    [Fact]
    public async Task A_caller_without_home_manage_is_refused_for_the_permission_not_the_value()
    {
        _authorization.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("no")));
        var request = new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 100) { BabyMonitorEnabled = true };

        var act = () => Service(optionEnabled: false).UpdateHomeSettingsAsync(Guid.NewGuid(), request, CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }
}

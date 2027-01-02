using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Users;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class OnboardingStatusTests
{
    [Fact]
    public async Task GetStatusAsync_shows_the_wizard_to_the_first_member_of_an_unconfigured_household()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatusAsync_shows_the_wizard_to_the_first_member_of_an_unconfigured_household));
        var user = await CreateUserAsync(dbContext, "admin", completedOnboarding: false);
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(user.Id, "pl-PL", null);

        status.ShouldShow.Should().BeTrue();
        status.HomeAlreadyConfigured.Should().BeFalse();
    }

    [Fact]
    public async Task GetStatusAsync_hides_the_wizard_from_a_user_joining_a_configured_household()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatusAsync_hides_the_wizard_from_a_user_joining_a_configured_household));
        await CreateUserAsync(dbContext, "admin", completedOnboarding: true);
        var joiner = await CreateUserAsync(dbContext, "joiner", completedOnboarding: false);
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(joiner.Id, "pl-PL", null);

        status.ShouldShow.Should().BeFalse();
        status.HomeAlreadyConfigured.Should().BeTrue();
    }

    [Fact]
    public async Task GetStatusAsync_stamps_the_joining_member_so_the_skip_survives_deleting_the_other_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatusAsync_stamps_the_joining_member_so_the_skip_survives_deleting_the_other_user));
        var founder = await CreateUserAsync(dbContext, "admin", completedOnboarding: true);
        var joiner = await CreateUserAsync(dbContext, "joiner", completedOnboarding: false);
        var service = CreateService(dbContext);

        (await service.GetStatusAsync(joiner.Id, "pl-PL", null)).ShouldShow.Should().BeFalse();

        dbContext.Users.Remove(await dbContext.Users.SingleAsync(u => u.Id == founder.Id));
        await dbContext.SaveChangesAsync();

        (await service.GetStatusAsync(joiner.Id, "pl-PL", null)).ShouldShow.Should().BeFalse();
    }

    [Fact]
    public async Task GetStatusAsync_hides_the_wizard_from_a_user_who_already_completed_it()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatusAsync_hides_the_wizard_from_a_user_who_already_completed_it));
        var user = await CreateUserAsync(dbContext, "admin", completedOnboarding: true);
        var service = CreateService(dbContext);

        var status = await service.GetStatusAsync(user.Id, "pl-PL", null);

        status.ShouldShow.Should().BeFalse();
    }

    private static async Task<User> CreateUserAsync(ReeveDbContext dbContext, string userName, bool completedOnboarding)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        if (completedOnboarding)
        {
            user.MarkOnboardingCompleted(DateTimeOffset.UtcNow);
        }

        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task CompleteAsync_announces_the_home_when_the_first_onboarding_sets_it()
    {
        var changes = Substitute.For<IChangeChannel>();
        using var dbContext = WatchedDbContext.Create(nameof(CompleteAsync_announces_the_home_when_the_first_onboarding_sets_it), changes);
        dbContext.SeedHome(SeedIds.HomeId);
        var user = await CreateUserAsync(dbContext, "admin", completedOnboarding: false);
        changes.ClearReceivedCalls();

        await CreateService(dbContext).CompleteAsync(
            user.Id, new Reeve.Contracts.CompleteOnboardingRequest(null, "Europe/Warsaw", "pl-PL", "PLN", null, false));

        await changes.Received(1).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Home)), Arg.Any<CancellationToken>());
        HomeConfigs.Read(dbContext).TimeZoneId.Should().Be("Europe/Warsaw");
    }

    [Fact]
    public async Task CompleteAsync_leaves_the_home_unannounced_for_a_later_member()
    {
        var changes = Substitute.For<IChangeChannel>();
        using var dbContext = WatchedDbContext.Create(nameof(CompleteAsync_leaves_the_home_unannounced_for_a_later_member), changes);
        dbContext.SeedHome(SeedIds.HomeId);
        await CreateUserAsync(dbContext, "admin", completedOnboarding: true);
        var joiner = await CreateUserAsync(dbContext, "joiner", completedOnboarding: false);
        changes.ClearReceivedCalls();

        await CreateService(dbContext).CompleteAsync(
            joiner.Id, new Reeve.Contracts.CompleteOnboardingRequest(null, "Europe/Warsaw", "pl-PL", "PLN", null, false));

        await changes.DidNotReceive().PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Home)), Arg.Any<CancellationToken>());
    }

    private static OnboardingService CreateService(ReeveDbContext dbContext)
    {
        return new OnboardingService(
            dbContext,
            Substitute.For<IDemoContentSeedRuns>(),
            Substitute.For<IDemoContentPreflight>(),
            Substitute.For<IAuditWriter>(),
            HomeConfigs.Default,
            new TestClock(DateTimeOffset.UtcNow),
            NullLogger<OnboardingService>.Instance);
    }
}

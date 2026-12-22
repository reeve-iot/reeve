using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Users;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Users;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class OnboardingServiceTests : IDisposable
{
    private readonly ReeveDbContext _dbContext;
    private readonly IDemoContentSeedRuns _demoRuns = Substitute.For<IDemoContentSeedRuns>();
    private readonly IDemoContentPreflight _demoPreflight = Substitute.For<IDemoContentPreflight>();
    private readonly IAuditWriter _auditWriter = Substitute.For<IAuditWriter>();
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();

    public OnboardingServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _dbContext = new ReeveDbContext(options);
        _clock.UtcNow.Returns(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task CompleteAsync_FirstOnboarding_SetsHomeTimezoneAndName()
    {
        var user = AddUser("alice");
        await _dbContext.SaveChangesAsync();

        var sut = CreateSut();
        await sut.CompleteAsync(user.Id, Request(homeName: "Alice's House", timezone: "Europe/Warsaw"));

        var home = await _dbContext.Homes.AsNoTracking().SingleAsync();
        home.TimeZoneId.Should().Be("Europe/Warsaw");
        home.Name.Should().Be("Alice's House");
    }

    [Fact]
    public async Task CompleteAsync_SecondOnboarding_DoesNotChangeHomeTimezone()
    {
        var alice = AddUser("alice");
        var bob = AddUser("bob");
        await _dbContext.SaveChangesAsync();

        var sut = CreateSut();

        await sut.CompleteAsync(alice.Id, Request(homeName: "Shared Home", timezone: "Europe/Warsaw"));

        await sut.CompleteAsync(bob.Id, Request(homeName: "Bob's Place", timezone: "America/New_York"));

        var home = await _dbContext.Homes.AsNoTracking().SingleAsync();
        home.TimeZoneId.Should().Be("Europe/Warsaw");
        home.Name.Should().Be("Shared Home");
    }

    [Fact]
    public async Task CompleteAsync_SecondOnboarding_StillMarksUserComplete()
    {
        var alice = AddUser("alice");
        var bob = AddUser("bob");
        await _dbContext.SaveChangesAsync();

        var sut = CreateSut();
        await sut.CompleteAsync(alice.Id, Request(timezone: "Europe/Warsaw"));
        await sut.CompleteAsync(bob.Id, Request(timezone: "America/New_York"));

        var reloadedBob = await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == bob.Id);
        reloadedBob.OnboardingCompletedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task CompleteAsync_refuses_a_second_completion_by_the_same_user_and_changes_nothing()
    {
        var alice = AddUser("alice");
        await _dbContext.SaveChangesAsync();
        var sut = CreateSut();
        await sut.CompleteAsync(alice.Id, Request(homeName: "Alice's House", timezone: "Europe/Warsaw"));

        var second = () => sut.CompleteAsync(alice.Id, Request(homeName: "Renamed", timezone: "America/New_York") with { ChoseDemo = true });

        await second.Should().ThrowAsync<OnboardingAlreadyCompletedException>();
        var home = await _dbContext.Homes.AsNoTracking().SingleAsync();
        home.Name.Should().Be("Alice's House");
        home.TimeZoneId.Should().Be("Europe/Warsaw");
        await _demoRuns.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
    }

    [Fact]
    public async Task CompleteAsync_WithDemo_StartsTheUsersRun_AndCompletesWithoutWaitingForIt()
    {
        var alice = AddUser("alice");
        await _dbContext.SaveChangesAsync();

        DemoContentTarget? captured = null;
        _demoRuns
            .StartAsync(Arg.Do<DemoContentTarget>(t => captured = t), Arg.Any<CancellationToken>())
            .Returns(new DemoContentSeedStatusResponse("run-1", DemoContentSeedStates.Queued));

        var sut = CreateSut();
        var response = await sut.CompleteAsync(alice.Id, Request(homeName: "Alice's House") with { ChoseDemo = true });

        response.DemoStatus.Should().Be("queued");
        response.DemoSeed.Should().NotBeNull();
        response.DemoSeed!.RunId.Should().Be("run-1");
        response.DemoSeed.State.Should().Be(DemoContentSeedStates.Queued);
        captured!.OwnerUserId.Should().Be(alice.Id);
        captured.HomeId.Should().Be((await _dbContext.Homes.AsNoTracking().SingleAsync()).Id);
        (await _dbContext.Users.AsNoTracking().SingleAsync(u => u.Id == alice.Id)).OnboardingCompletedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task CompleteAsync_WithoutDemo_StartsNoRun()
    {
        var alice = AddUser("alice");
        await _dbContext.SaveChangesAsync();

        var response = await CreateSut().CompleteAsync(alice.Id, Request());

        response.DemoStatus.Should().Be("skipped");
        response.DemoSeed.Should().BeNull();
        await _demoRuns.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
    }

    [Fact]
    public async Task SeedDemoContentAsync_AnswersTheStartedRunForTheHome_AndAuditsTheRequest()
    {
        var alice = AddUser("alice");
        var home = new Home(Guid.NewGuid(), "Shared Home", _clock.UtcNow);
        _dbContext.Homes.Add(home);
        await _dbContext.SaveChangesAsync();
        var started = new DemoContentSeedStatusResponse("run-1", DemoContentSeedStates.Queued);
        DemoContentTarget? captured = null;
        _demoRuns
            .StartAsync(Arg.Do<DemoContentTarget>(t => captured = t), Arg.Any<CancellationToken>())
            .Returns(started);

        var status = await CreateSut().SeedDemoContentAsync(alice.Id);

        status.Should().Be(started);
        captured.Should().Be(new DemoContentTarget(home.Id, alice.Id, alice.Id, ManageFavorites: true));
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "home.demo-content.requested" && entry.EntityId == home.Id && entry.ActorUserId == alice.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetLatestDemoContentRunAsync_AnswersTheRunTheClusterKnows_WithoutAnAuditEntry()
    {
        var latest = new DemoContentSeedStatusResponse("run-1", DemoContentSeedStates.Failed, "error", "It broke.");
        _demoRuns.GetLatestAsync(Arg.Any<CancellationToken>()).Returns(latest);

        (await CreateSut().GetLatestDemoContentRunAsync()).Should().Be(latest);
    }

    [Fact]
    public async Task SeedDemoContentAsync_NoHome_FailsWithAReasonWithoutStartingARun()
    {
        var alice = AddUser("alice");
        await _dbContext.SaveChangesAsync();

        var response = await CreateSut().SeedDemoContentAsync(alice.Id);

        response.State.Should().Be(DemoContentSeedStates.Failed);
        response.Detail.Should().NotBeNullOrWhiteSpace();
        await _demoRuns.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
    }

    [Fact]
    public async Task GetStatusAsync_never_derives_a_zone_from_the_language()
    {
        var user = AddUser("alice");
        await _dbContext.SaveChangesAsync();

        var zones = new List<string>();
        foreach (var language in new[] { "en-US", "pl-PL", "de-DE", "pt-BR", "xx-YY", "" })
        {
            zones.Add((await CreateSut().GetStatusAsync(user.Id, language, acceptTimezone: null)).SuggestedTimezone);
        }

        zones.Distinct().Should().ContainSingle("the language says nothing about where the household is");
    }

    [Fact]
    public async Task GetStatusAsync_prefers_the_browser_zone_over_any_language_default()
    {
        var user = AddUser("alice");
        await _dbContext.SaveChangesAsync();

        var unknownLanguage = await CreateSut().GetStatusAsync(user.Id, "xx-YY", "Asia/Tokyo");
        var knownLanguage = await CreateSut().GetStatusAsync(user.Id, "pl-PL", "Asia/Tokyo");

        unknownLanguage.SuggestedTimezone.Should().Be("Asia/Tokyo");
        knownLanguage.SuggestedTimezone.Should().Be("Asia/Tokyo");
    }

    [Fact]
    public async Task CompleteAsync_WhenTheDeploymentManagesTheHome_LeavesTheStoredHomeAloneAndAnnouncesNothing()
    {
        var user = AddUser("alice");
        _dbContext.Homes.Add(new Home(Reeve.Infrastructure.Persistence.SeedData.SeedIds.HomeId, "Stored", _clock.UtcNow));
        await _dbContext.SaveChangesAsync();
        var writer = HomeConfigs.Writer();
        var sut = CreateSut(HomeConfigs.Managed(new HomeConfig("Cabin", 1, 2, 100, "America/New_York", "en-US", "USD")), writer);

        await sut.CompleteAsync(user.Id, Request(homeName: "Typed", timezone: "Europe/Warsaw", locale: "pl-PL", currency: "PLN"));

        var home = await _dbContext.Homes.AsNoTracking().SingleAsync();
        home.Name.Should().Be("Stored");
        home.TimeZoneId.Should().Be("Etc/UTC");
        home.Locale.Should().BeNull();
        home.Currency.Should().BeNull();
        writer.Entries.Should().BeEmpty();
        (await _dbContext.Users.AsNoTracking().SingleAsync()).OnboardingCompletedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task CompleteAsync_WhenTheDeploymentManagesTheHomeAndNoRowExists_CreatesTheRowFromTheDeclaredNameOnly()
    {
        var user = AddUser("alice");
        await _dbContext.SaveChangesAsync();
        var writer = HomeConfigs.Writer();
        var sut = CreateSut(HomeConfigs.Managed(new HomeConfig("Cabin", 1, 2, 100, "America/New_York", "en-US", "USD")), writer);

        await sut.CompleteAsync(user.Id, Request(homeName: "Typed", timezone: "Europe/Warsaw"));

        var home = await _dbContext.Homes.AsNoTracking().SingleAsync();
        home.Name.Should().Be("Cabin");
        home.TimeZoneId.Should().Be("Etc/UTC");
        writer.Entries.Should().BeEmpty();
    }

    private User AddUser(string name)
    {
        var user = new User(Guid.NewGuid(), name, name, $"{name}@example.com", UserStatus.Active, false);
        _dbContext.Users.Add(user);
        return user;
    }

    private static CompleteOnboardingRequest Request(
        string? homeName = null,
        string timezone = "Europe/Warsaw",
        string locale = "en-US",
        string currency = "EUR") =>
        new(HomeName: homeName, Timezone: timezone, Locale: locale, Currency: currency, FirstRoomName: null, ChoseDemo: false);

    private OnboardingService CreateSut(IFeatureConfig<HomeConfig>? homeConfig = null, RecordingConfigChangeWriter? writer = null) => new(
        _dbContext,
        _demoRuns,
        _demoPreflight,
        _auditWriter,
        writer ?? HomeConfigs.Writer(),
        homeConfig ?? HomeConfigs.Default,
        _clock,
        Substitute.For<ILogger<OnboardingService>>());

    public void Dispose() => _dbContext.Dispose();
}

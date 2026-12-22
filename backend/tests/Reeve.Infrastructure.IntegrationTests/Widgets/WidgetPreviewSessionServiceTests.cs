using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Widgets;

namespace Reeve.Infrastructure.IntegrationTests.Widgets;

[Collection("InfrastructureIntegration")]
public sealed class WidgetPreviewSessionServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 4, 28, 10, 0, 0, TimeSpan.Zero);

    private readonly TestClock clock = new(Start);
    private readonly string database = $"widget-preview-{Guid.NewGuid():N}";
    private readonly Guid owner = Guid.NewGuid();

    [Fact]
    public async Task A_session_created_on_one_replica_is_served_and_ended_by_another()
    {
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await using var other = TestDbContextFactory.Create(database, ensureFresh: false);
        var repository = Guid.NewGuid();

        var created = await ServiceOver(db).CreateAsync(owner, repository, "energy-flow", TestContext.Current.CancellationToken);

        created.CreatedUtc.Should().Be(Start);
        created.ExpiresUtc.Should().Be(Start.AddMinutes(15));
        created.RepositoryId.Should().Be(repository);
        (await ServiceOver(other).GetAsync(created.SessionId, owner, TestContext.Current.CancellationToken)).Should().Be(created);

        await ServiceOver(other).EndAsync(created.SessionId, TestContext.Current.CancellationToken);

        (await ServiceOver(db).GetAsync(created.SessionId, owner, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task A_session_is_unknown_to_everyone_but_its_owner()
    {
        await using var db = await TestDbContextFactory.CreateAsync(database);
        var service = ServiceOver(db);
        var created = await service.CreateAsync(owner, Guid.NewGuid(), "clock", TestContext.Current.CancellationToken);

        (await service.GetAsync(created.SessionId, Guid.NewGuid(), TestContext.Current.CancellationToken)).Should().BeNull();
        (await service.GetAsync(created.SessionId, owner, TestContext.Current.CancellationToken)).Should().Be(created);
    }

    [Fact]
    public async Task A_session_ends_with_its_lifetime()
    {
        await using var db = await TestDbContextFactory.CreateAsync(database);
        var service = ServiceOver(db);
        var created = await service.CreateAsync(owner, Guid.NewGuid(), "clock", TestContext.Current.CancellationToken);

        clock.UtcNow = created.ExpiresUtc;

        (await service.GetAsync(created.SessionId, owner, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    private WidgetPreviewSessionService ServiceOver(ReeveDbContext db) => new(
        new PostgresOneTimeTokens(db, TestDbContextFactory.DataProtectionProvider, clock),
        Options.Create(new WidgetGalleryOptions { PreviewSessionTtlMinutes = 15 }),
        clock);
}

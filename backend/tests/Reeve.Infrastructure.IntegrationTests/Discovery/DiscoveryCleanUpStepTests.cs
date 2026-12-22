using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

[Collection("InfrastructureIntegration")]
public sealed class DiscoveryCleanUpStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly IObjectStorage storage = Substitute.For<IObjectStorage>();

    [Fact]
    public async Task Inventory_not_seen_within_the_window_is_deleted_and_a_row_at_its_edge_stays()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.NodeHardwareInventoryItems.AddRange(
            Item("node-1", "/dev/serial/by-id/usb-fresh", Now),
            Item("node-1", "/dev/serial/by-id/usb-edge", Now - TimeSpan.FromMinutes(60)),
            Item("node-1", "/dev/serial/by-id/usb-stale", Now - TimeSpan.FromHours(3)),
            Item("node-2", "/dev/serial/by-id/usb-stale2", Now - TimeSpan.FromDays(2)));
        await db.SaveChangesAsync();

        await Step(db, new DiscoveryOptions { InventoryTtlMinutes = 60 }).RunAsync(CancellationToken.None);

        (await db.NodeHardwareInventoryItems.AsNoTracking().Select(item => item.DevicePath).ToListAsync())
            .Should().BeEquivalentTo("/dev/serial/by-id/usb-fresh", "/dev/serial/by-id/usb-edge");
    }

    [Fact]
    public async Task Expired_candidates_go_with_their_stored_details_and_a_just_expired_one_stays()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.DiscoveredCandidates.AddRange(
            Candidate("expired", expiresAt: Now.AddDays(-1)),
            Candidate("just-expired", expiresAt: Now.AddMinutes(-5)),
            Candidate("current", expiresAt: Now.AddHours(1)));
        await db.SaveChangesAsync();

        (await Step(db, new DiscoveryOptions()).RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.Done>();

        (await RemainingAsync(db)).Should().BeEquivalentTo("just-expired", "current");
        await storage.Received(1).DeleteAsync(DiscoveredCandidate.MetadataKey("mdns", "expired"), Arg.Any<CancellationToken>());
        await storage.ReceivedWithAnyArgs(1).DeleteAsync(default!, default);
    }

    [Fact]
    public async Task Candidates_over_the_limit_go_from_the_one_seen_longest_ago()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.DiscoveredCandidates.AddRange(
            Candidate("expired", expiresAt: Now.AddDays(-1)),
            Candidate("oldest", expiresAt: Now.AddHours(1), lastSeen: Now.AddMinutes(-50)),
            Candidate("older", expiresAt: Now.AddHours(1), lastSeen: Now.AddMinutes(-40)),
            Candidate("newest", expiresAt: Now.AddHours(1), lastSeen: Now.AddMinutes(-1)));
        await db.SaveChangesAsync();

        await Step(db, new DiscoveryOptions { MaxCandidates = 2 }).RunAsync(CancellationToken.None);

        (await RemainingAsync(db)).Should().BeEquivalentTo("older", "newest");
    }

    [Fact]
    public async Task A_candidate_whose_details_cannot_be_deleted_stays_and_is_named_after_the_others_went()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.DiscoveredCandidates.AddRange(
            Candidate("stuck", expiresAt: Now.AddDays(-2)),
            Candidate("expired", expiresAt: Now.AddDays(-1)));
        db.NodeHardwareInventoryItems.Add(Item("node-1", "/dev/serial/by-id/usb-stale", Now - TimeSpan.FromDays(30)));
        await db.SaveChangesAsync();
        storage.DeleteAsync(DiscoveredCandidate.MetadataKey("mdns", "stuck"), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new IOException("the store is read-only"));

        var run = () => Step(db, new DiscoveryOptions()).RunAsync(CancellationToken.None);

        (await run.Should().ThrowAsync<AggregateException>()).Which.Message.Should()
            .Contain("mdns stuck: the store is read-only").And.NotContain("mdns expired");
        (await RemainingAsync(db)).Should().Equal("stuck");
        (await db.NodeHardwareInventoryItems.CountAsync()).Should().Be(0);
    }

    private DiscoveryCleanUpStep Step(ReeveDbContext db, DiscoveryOptions options)
    {
        var provider = Substitute.For<IObjectStorageProvider>();
        provider.ForCore("discovery").Returns(storage);
        return new DiscoveryCleanUpStep(
            db, provider, Options.Create(options), new FakeTimeProvider(Now), NullLogger<DiscoveryCleanUpStep>.Instance);
    }

    private static Task<List<string>> RemainingAsync(ReeveDbContext db) =>
        db.DiscoveredCandidates.AsNoTracking().Select(candidate => candidate.Identifier).ToListAsync();

    private static DiscoveredCandidate Candidate(string identifier, DateTimeOffset expiresAt, DateTimeOffset? lastSeen = null) =>
        new(Guid.NewGuid(), "mdns", identifier, null, Now.AddDays(-3), lastSeen ?? Now.AddDays(-3), expiresAt);

    private static NodeHardwareInventoryItem Item(string node, string path, DateTimeOffset lastSeen) =>
        new(Guid.NewGuid(), node, "usb-serial", path, "L", null, firstSeenUtc: lastSeen, lastSeenUtc: lastSeen);
}

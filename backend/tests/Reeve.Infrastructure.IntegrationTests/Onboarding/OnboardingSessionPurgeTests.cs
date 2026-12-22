using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Onboarding;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Onboarding;

[Collection("InfrastructureIntegration")]
public sealed class OnboardingSessionPurgeTests
{
    private static readonly DateTimeOffset Start = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_purge_deletes_only_sessions_that_ended_before_the_retention()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(The_purge_deletes_only_sessions_that_ended_before_the_retention)}-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        db.SeedUser(userId);
        await db.SaveChangesAsync();
        var clock = new TestClock(Start);
        var store = new OnboardingSessionStore(db, clock, Options.Create(new OnboardingSessionOptions { TerminalRetentionMinutes = 60 }));

        var failed = await store.CreateAsync(userId, "matter", instanceId);
        await store.BeginCommissioningAsync(failed.Id);
        await store.FailAsync(failed.Id, OnboardingFailureKind.Terminal, "boom");
        var cancelled = await store.CreateAsync(userId, "matter", instanceId);
        await store.CancelAsync(cancelled.Id);
        var pending = await store.CreateAsync(userId, "matter", instanceId);

        clock.UtcNow = Start.AddMinutes(30);
        (await store.PurgeTerminalAsync()).Should().Be(0);

        clock.UtcNow = Start.AddMinutes(61);
        (await store.PurgeTerminalAsync()).Should().Be(2);
        (await db.OnboardingSessions.AsNoTracking().Select(session => session.Id).ToListAsync()).Should().Equal(pending.Id);
    }
}

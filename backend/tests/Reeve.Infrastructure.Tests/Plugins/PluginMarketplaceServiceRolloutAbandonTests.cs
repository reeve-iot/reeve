using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginMarketplaceServiceRolloutAbandonTests : IDisposable
{
    private const string PluginTypeId = "matter";
    private const string Installed = "6.1.0";
    private const string Candidate = "6.2.0";
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly PluginAutoUpdateSubscription sub;

    public PluginMarketplaceServiceRolloutAbandonTests()
    {
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sub = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, Guid.NewGuid(), Installed, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private PluginMarketplaceService Service()
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return new PluginMarketplaceService(
            db, authz, audit, new FixedClock(), Substitute.For<IPluginRepositoryService>(),
            NullLogger<PluginMarketplaceService>.Instance, updates, null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
    }

    private Guid Intent(string type = PluginTypeId, string version = Candidate)
    {
        var intent = Guid.NewGuid();
        updates.IntentAsync(intent, Arg.Any<CancellationToken>()).Returns(new PluginIntentTarget(type, version));
        return intent;
    }

    private void AssertAwaitingTheRollback(int attempts)
    {
        sub.AutoUpdateAttemptVersion.Should().Be(Candidate);
        sub.AutoUpdateAttemptStartedUtc.Should().NotBeNull("the sweep settles the abandoned rollout once its rollback ends");
        sub.AutoUpdateAttempts.Should().Be(attempts);
        sub.BaselineVersion.Should().Be(Installed, "the version is declined when the rollback has ended, not while it runs");
        audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    private void AssertUntouched()
    {
        sub.BaselineVersion.Should().Be(Installed);
        sub.AutoUpdateAttemptVersion.Should().BeNull();
        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
        audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task Abandoning_a_rollout_nobody_awaits_makes_the_subscription_await_it()
    {
        await Service().RecordRolloutAbandonedAsync(Intent(), rollbackRequested: true);

        AssertAwaitingTheRollback(attempts: 1);
    }

    [Fact]
    public async Task Abandoning_the_rollout_the_sweep_staged_leaves_its_attempt_as_it_is()
    {
        sub.BeginAttempt(Candidate, DateTimeOffset.UnixEpoch);
        db.SaveChanges();

        await Service().RecordRolloutAbandonedAsync(Intent(), rollbackRequested: true);

        sub.AutoUpdateAttemptStartedUtc.Should().Be(DateTimeOffset.UnixEpoch, "it is the same attempt, not a new one");
        sub.AutoUpdateAttempts.Should().Be(1);
        sub.BaselineVersion.Should().Be(Installed);
    }

    [Fact]
    public async Task Abandoning_the_same_update_twice_is_one_attempt()
    {
        var intent = Intent();
        var service = Service();

        await service.RecordRolloutAbandonedAsync(intent, rollbackRequested: true);
        await service.RecordRolloutAbandonedAsync(intent, rollbackRequested: true);

        AssertAwaitingTheRollback(attempts: 1);
    }

    [Fact]
    public async Task An_abandon_that_did_not_request_a_rollback_is_not_a_decision()
    {
        await Service().RecordRolloutAbandonedAsync(Intent(), rollbackRequested: false);

        AssertUntouched();
    }

    [Fact]
    public async Task Abandoning_an_update_while_another_version_is_awaited_leaves_that_attempt_alone()
    {
        sub.BeginAttempt("6.3.0", DateTimeOffset.UnixEpoch);
        db.SaveChanges();

        await Service().RecordRolloutAbandonedAsync(Intent(), rollbackRequested: true);

        sub.AutoUpdateAttemptVersion.Should().Be("6.3.0");
        sub.AutoUpdateAttempts.Should().Be(1);
    }

    [Fact]
    public async Task Abandoning_an_update_nobody_has_on_record_changes_nothing()
    {
        await Service().RecordRolloutAbandonedAsync(Guid.NewGuid(), rollbackRequested: true);

        AssertUntouched();
    }

    [Fact]
    public async Task Abandoning_an_update_of_another_plugin_type_leaves_this_subscription_alone()
    {
        await Service().RecordRolloutAbandonedAsync(Intent(type: "zwave"), rollbackRequested: true);

        AssertUntouched();
    }

    [Fact]
    public async Task Abandoning_a_version_below_what_is_installed_changes_nothing()
    {
        db.PluginInstallations.Add(new PluginInstallation(sub.RepositoryId, PluginTypeId, "6.3.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.SaveChanges();

        await Service().RecordRolloutAbandonedAsync(Intent(), rollbackRequested: true);

        AssertUntouched();
    }

    [Fact]
    public async Task Abandoning_a_version_the_mode_would_not_have_offered_changes_nothing()
    {
        sub.SetMode(PluginAutoUpdateMode.FollowLatestPatch);
        db.SaveChanges();

        await Service().RecordRolloutAbandonedAsync(Intent(), rollbackRequested: true);

        AssertUntouched();
    }

    private sealed class FixedClock : ISystemClock { public DateTimeOffset UtcNow => Now; }
}

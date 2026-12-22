using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts.Applications;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Applications;

public sealed class PluginPoolFollowerTests
{
    private static readonly Guid SystemUserId = Guid.Parse("0d9f3c52-6a1e-4b7d-8f20-5c3e9a1b7d64");
    private static readonly Guid GarageId = Guid.Parse("2f4b6d8e-1a3c-4e5f-9b7d-0c2e4a6b8d1f");
    private static readonly Guid AtticId = Guid.Parse("8c1e3a5b-7d9f-4b2c-a4e6-1f3b5d7c9e2a");

    private readonly IWorkloadApplicationService applications = Substitute.For<IWorkloadApplicationService>();
    private readonly IPluginSystemUserResolver systemUsers = Substitute.For<IPluginSystemUserResolver>();

    private readonly FakeBackendReplicas replicas = new();

    public PluginPoolFollowerTests()
    {
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(SystemUserId);
        applications.ListAsync(Arg.Any<CancellationToken>()).Returns([Pool(GarageId), Pool(AtticId)]);
    }

    [Fact]
    public async Task Pools_whose_update_widens_nothing_are_updated_as_the_system_user_with_the_fingerprints_previewed()
    {
        PreviewReturns(Preview(automatic: true));

        var outcome = await Follower().FollowAsync(TestContext.Current.CancellationToken);

        outcome.Should().Be(PluginPoolFollowOutcome.Started);
        await applications.Received(1).UpdatePluginPoolsAsync(
            SystemUserId,
            Arg.Is<IReadOnlyDictionary<Guid, string>>(fingerprints => fingerprints.Count == 2
                && fingerprints[GarageId] == $"fingerprint-{GarageId}"
                && fingerprints[AtticId] == $"fingerprint-{AtticId}"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pools_whose_update_widens_their_consent_or_needs_a_privileged_install_wait_for_a_review()
    {
        PreviewReturns(Preview(automatic: false));

        var outcome = await Follower().FollowAsync(TestContext.Current.CancellationToken);

        outcome.Should().Be(PluginPoolFollowOutcome.NeedsReview);
        await applications.DidNotReceiveWithAnyArgs().UpdatePluginPoolsAsync(default, default!, default);
    }

    [Fact]
    public async Task Pools_that_run_this_builds_manifest_are_left_alone()
    {
        PreviewReturns(null);

        var outcome = await Follower().FollowAsync(TestContext.Current.CancellationToken);

        outcome.Should().Be(PluginPoolFollowOutcome.NothingToUpdate);
        await applications.DidNotReceiveWithAnyArgs().UpdatePluginPoolsAsync(default, default!, default);
    }

    [Fact]
    public async Task Nothing_is_started_while_a_pool_is_being_updated()
    {
        applications.ListAsync(Arg.Any<CancellationToken>()).Returns([Pool(GarageId), Pool(AtticId) with { UpdateIntentId = Guid.NewGuid() }]);
        PreviewReturns(Preview(automatic: true));

        var outcome = await Follower().FollowAsync(TestContext.Current.CancellationToken);

        outcome.Should().Be(PluginPoolFollowOutcome.Updating);
        await applications.DidNotReceiveWithAnyArgs().PreviewPluginPoolsUpdateAsync(default);
        await applications.DidNotReceiveWithAnyArgs().UpdatePluginPoolsAsync(default, default!, default);
    }

    [Fact]
    public async Task Nothing_is_started_while_the_update_is_held()
    {
        applications.PreviewPluginPoolsUpdateAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new ApplicationRefusedException(ApplicationRefusedException.Held, "A workload provider switch is pending."));

        var outcome = await Follower().FollowAsync(TestContext.Current.CancellationToken);

        outcome.Should().Be(PluginPoolFollowOutcome.Refused);
        await applications.DidNotReceiveWithAnyArgs().UpdatePluginPoolsAsync(default, default!, default);
    }

    [Fact]
    public async Task Nothing_is_started_while_replicas_run_different_builds()
    {
        PreviewReturns(Preview(automatic: true));
        replicas.Active = [replicas.Self, new ReplicaInfo("replica-2", "another build", "127.0.0.2", DateTimeOffset.UnixEpoch)];

        var split = await Follower().FollowAsync(TestContext.Current.CancellationToken);

        split.Should().Be(PluginPoolFollowOutcome.BuildsDiffer);
        applications.ReceivedCalls().Should().BeEmpty();

        replicas.Active = [replicas.Self, new ReplicaInfo("replica-2", replicas.Self.Build, "127.0.0.2", DateTimeOffset.UnixEpoch)];

        (await Follower().FollowAsync(TestContext.Current.CancellationToken)).Should().Be(PluginPoolFollowOutcome.Started);
    }

    [Fact]
    public async Task An_update_that_is_refused_is_left_to_the_next_round()
    {
        PreviewReturns(Preview(automatic: true));
        applications.UpdatePluginPoolsAsync(default, default!, default)
            .ReturnsForAnyArgs(Task.FromException<Guid?>(new ApplicationRefusedException(ApplicationRefusedException.Busy, "An update runs.")));

        var outcome = await Follower().FollowAsync(TestContext.Current.CancellationToken);

        outcome.Should().Be(PluginPoolFollowOutcome.Refused);
    }

    [Fact]
    public async Task The_unit_follows_the_build_when_it_starts_and_again_every_minute()
    {
        var time = new FakeTimeProvider();
        var rounds = new SemaphoreSlim(0);
        PreviewReturns(null);
        applications.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            rounds.Release();
            return Task.FromResult<IReadOnlyList<ApplicationDto>>([Pool(GarageId)]);
        });
        var unit = new PluginPoolFollowerOwnedUnit(Follower(), time, NullLogger<PluginPoolFollowerOwnedUnit>.Instance);
        var ct = TestContext.Current.CancellationToken;

        await unit.StartAsync(ct);
        await rounds.WaitAsync(ct);
        rounds.CurrentCount.Should().Be(0);
        time.Advance(PluginPoolFollowerOwnedUnit.Interval);
        await rounds.WaitAsync(ct);
        await unit.StopAsync(ct);

        await applications.Received(2).ListAsync(Arg.Any<CancellationToken>());
    }

    private PluginPoolFollower Follower()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => applications);
        return new PluginPoolFollower(
            replicas,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            systemUsers,
            NullLogger<PluginPoolFollower>.Instance);
    }

    private void PreviewReturns(PluginPoolsUpdatePreviewResponse? preview)
        => applications.PreviewPluginPoolsUpdateAsync(Arg.Any<CancellationToken>()).Returns(preview);

    private static PluginPoolsUpdatePreviewResponse Preview(bool automatic) => new()
    {
        FromVersion = "9.9.8",
        ToVersion = "9.9.9",
        DeploymentJson = "{}",
        Automatic = automatic,
        Pools = [PoolPreview(GarageId), PoolPreview(AtticId, widens: !automatic)],
    };

    private static PluginPoolUpdatePreview PoolPreview(Guid applicationId, bool widens = false) => new()
    {
        ApplicationId = applicationId,
        Enabled = true,
        Consent = new WorkloadConsentPreviewResponse { Ok = true },
        RequirementsFingerprint = $"fingerprint-{applicationId}",
        WidensConsent = widens,
    };

    private static ApplicationDto Pool(Guid id) => new()
    {
        Id = id,
        TypeId = PluginPoolApplication.TypeId,
        DisplayName = "Pool",
        Enabled = true,
        CreatedAtUtc = DateTimeOffset.UnixEpoch,
    };
}

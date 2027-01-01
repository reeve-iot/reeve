using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class PendingUpdateConsentTests : IDisposable
{
    private const string TypeId = "acme.agent";
    private static readonly DateTimeOffset At = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string store = Guid.NewGuid().ToString();
    private readonly InMemoryDatabaseRoot root = new();
    private readonly ReeveDbContext db;
    private readonly Guid installedRepository = Guid.NewGuid();
    private readonly Guid candidateRepository = Guid.NewGuid();

    public PendingUpdateConsentTests()
    {
        db = Context();
        db.PluginGrants.Add(new PluginGrant(
            installedRepository, TypeId, [PluginPermissions.WorkloadsDeploy], ["Light"], ["old.example.com"], At, installedVersion: "1.0.0"));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task While_the_update_is_open_the_consent_of_the_candidate_applies_and_nothing_else_widens()
    {
        await OpenRolloutAsync([PluginPermissions.WorkloadsDeploy]);

        var grant = (await EffectiveAsync())!;

        grant.RepositoryId.Should().Be(candidateRepository);
        grant.ConsentedProfile!.Workloads.Should().ContainKey("agent");
        grant.GrantedHosts().Should().Equal("old.example.com");
        grant.GrantedDeviceTypes().Should().Equal("Light");
    }

    [Fact]
    public async Task A_candidate_without_the_permission_to_deploy_leaves_the_running_consent_in_force()
    {
        await OpenRolloutAsync([]);

        var grant = (await EffectiveAsync())!;

        grant.RepositoryId.Should().Be(installedRepository);
        grant.ConsentedProfile.Should().BeNull();
    }

    [Fact]
    public async Task A_candidate_that_adds_deployment_overlays_a_running_grant_that_does_not_permit_it()
    {
        var running = await db.PluginGrants.SingleAsync(TestContext.Current.CancellationToken);
        running.SetGrants([], ["Light"], ["old.example.com"], At);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await OpenRolloutAsync([PluginPermissions.WorkloadsDeploy]);

        var grant = (await EffectiveAsync())!;

        grant.ConsentedProfile!.Workloads.Should().ContainKey("agent");
        grant.GrantedCodes().Should().BeEmpty();
    }

    [Fact]
    public async Task A_commit_that_lands_while_the_grant_is_read_does_not_bring_back_the_consent_before_it()
    {
        await OpenRolloutAsync([PluginPermissions.WorkloadsDeploy]);
        await using var reading = Context(new CommitOnFirstGrantRead(() =>
        {
            using var other = Context();
            var operation = other.PluginOperations.Single();
            operation.Commit(At);
            var grant = other.PluginGrants.Single();
            grant.SetConsentedProfile(Consent(), At);
            other.SaveChanges();
        }));

        var effective = await new GrantDeploymentConsentStore(reading)
            .GetEffectiveGrantAsync(TypeId, TestContext.Current.CancellationToken);

        effective!.ConsentedProfile!.Workloads.Should().ContainKey("agent");
    }

    [Theory]
    [InlineData(PluginOperationKind.Install)]
    [InlineData(PluginOperationKind.Update)]
    public async Task A_write_of_a_grant_is_refused_while_an_install_or_update_has_no_candidate_yet(PluginOperationKind kind)
    {
        db.PluginOperations.Add(new PluginOperation(
            kind, TypeId, installedRepository, "1.0.0", "2.0.0", Guid.NewGuid(), "replica-1", At));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var act = () => PluginGrantWrites.RefuseWhileUpdatingAsync(db, TypeId, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PluginUpdateInProgressException>();
    }

    [Fact]
    public async Task A_write_of_a_grant_is_taken_once_the_open_update_is_committed()
    {
        var operation = await OpenRolloutAsync([PluginPermissions.WorkloadsDeploy]);
        operation.Commit(At);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var act = () => PluginGrantWrites.RefuseWhileUpdatingAsync(db, TypeId, TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task After_the_commit_the_candidate_no_longer_overlays_the_stored_grant()
    {
        var operation = await OpenRolloutAsync([PluginPermissions.WorkloadsDeploy]);
        operation.Commit(At);
        await db.SaveChangesAsync();

        (await EffectiveAsync())!.RepositoryId.Should().Be(installedRepository);
    }

    [Fact]
    public async Task A_write_of_a_grant_is_refused_while_an_update_is_open()
    {
        await OpenRolloutAsync([PluginPermissions.WorkloadsDeploy]);

        var act = () => PluginGrantWrites.RefuseWhileUpdatingAsync(db, TypeId, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PluginUpdateInProgressException>();
    }

    private ReeveDbContext Context(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(store, root).AddInterceptors(interceptors).Options);

    private static ConsentedDeploymentProfile Consent() => new(new Dictionary<string, WorkloadPrivilegeRequirements>
    {
        ["agent"] = new() { Kind = WorkloadKind.Service },
    });

    private Task<PluginGrant?> EffectiveAsync() =>
        new GrantDeploymentConsentStore(db).GetEffectiveGrantAsync(TypeId, TestContext.Current.CancellationToken);

    private async Task<PluginOperation> OpenRolloutAsync(IReadOnlyList<string> codes)
    {
        var operation = new PluginOperation(
            PluginOperationKind.Update, TypeId, candidateRepository, "1.0.0", "2.0.0", Guid.NewGuid(), "replica-1", At);
        operation.EnterPool(At);
        operation.StartContainerUpdate(
            new PluginOperationCandidate(
                "2.0.0", default, null, null, null, codes, ["Switch"], ["new.example.com"],
                ConsentColumnJson.SerializeProfile(Consent())),
            [Guid.NewGuid()], At);
        db.PluginOperations.Add(operation);
        await db.SaveChangesAsync();
        return operation;
    }

    private sealed class CommitOnFirstGrantRead(Action commit) : IMaterializationInterceptor
    {
        private bool committed;

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is PluginGrant && !committed)
            {
                committed = true;
                commit();
            }

            return entity;
        }
    }
}

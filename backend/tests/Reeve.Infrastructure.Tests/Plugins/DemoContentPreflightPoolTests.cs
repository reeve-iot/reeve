using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Repositories;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DemoContentPreflightPoolTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase($"demo-preflight-{Guid.NewGuid():N}").Options);
    private readonly ConnectedPoolClients clients = new();
    private readonly IDemoWorkloadPreflight workloads = Substitute.For<IDemoWorkloadPreflight>();
    private readonly IResourceIndexService indexes = Substitute.For<IResourceIndexService>();
    private IFeatureConfig<IndexesConfig> declared = Substitute.For<IFeatureConfig<IndexesConfig>>();
    private readonly User administrator = new(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Active, true);

    public DemoContentPreflightPoolTests()
    {
        workloads.FindBlockerAsync(default, default!, default).ReturnsForAnyArgs((string?)null);
        db.Users.Add(administrator);
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), "virtual-devices", "0.1.0", administrator.Id, Now));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task Without_a_pool_the_answer_names_the_missing_pool()
    {
        var answer = await CheckAsync();

        (answer.Ready, answer.Blocker).Should().Be((false, DemoContentBlockers.NoPluginPool));
    }

    [Fact]
    public async Task With_pools_but_no_default_the_answer_says_so()
    {
        Pool("garage", isDefault: false);
        clients.Connect("garage");

        var answer = await CheckAsync();

        (answer.Ready, answer.Blocker).Should().Be((false, DemoContentBlockers.PluginPoolNotReady));
        answer.Reason.Should().Contain("no pool is the default");
    }

    [Fact]
    public async Task A_default_pool_that_does_not_run_yet_holds_the_demo_back()
    {
        Pool("garage", isDefault: true);

        var answer = await CheckAsync();

        (answer.Ready, answer.Blocker).Should().Be((false, DemoContentBlockers.PluginPoolNotReady));
        answer.Reason.Should().Contain("'Garage' is not running yet");
    }

    [Fact]
    public async Task A_running_default_pool_clears_the_way()
    {
        Pool("garage", isDefault: true);
        clients.Connect("garage");

        (await CheckAsync()).Should().Be(new DemoContentPreflightResponse(Ready: true));
    }

    [Fact]
    public async Task The_pool_the_demo_plugin_is_assigned_to_counts_before_the_default()
    {
        Pool("garage", isDefault: true);
        Pool("attic", isDefault: false);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment("virtual-devices", "attic", Now));
        db.SaveChanges();
        clients.Connect("garage");

        (await CheckAsync()).Reason.Should().Contain("'Attic' is not running yet");
    }

    [Fact]
    public async Task While_the_plugin_list_was_never_loaded_the_answer_says_it_is_loading_and_starts_no_other_sync()
    {
        FreshHomeWithARunningPool();
        OfficialIndex();

        var answer = await CheckAsync();

        (answer.Ready, answer.Blocker).Should().Be((false, DemoContentBlockers.PluginListLoading));
        await indexes.DidNotReceiveWithAnyArgs().SyncIndexAsync(default, default, default);
    }

    [Fact]
    public async Task While_a_plugin_of_the_loaded_list_was_never_read_the_answer_still_says_it_is_loading()
    {
        FreshHomeWithARunningPool();
        var index = OfficialIndex();
        index.MarkSyncSuccess(null, null, Now);
        RepositoryOf(index, "matter").MarkSyncSuccess(Now);
        RepositoryOf(index, "virtual-devices");
        db.SaveChanges();

        var answer = await CheckAsync();

        (answer.Ready, answer.Blocker).Should().Be((false, DemoContentBlockers.PluginListLoading));
        await indexes.DidNotReceiveWithAnyArgs().SyncIndexAsync(default, default, default);
    }

    [Fact]
    public async Task A_loaded_list_without_the_demo_plugin_is_synced_once_more_before_the_answer()
    {
        FreshHomeWithARunningPool();
        var index = OfficialIndex();
        index.MarkSyncSuccess(null, null, Now);
        RepositoryOf(index, "matter").MarkSyncSuccess(Now);
        db.SaveChanges();

        var answer = await CheckAsync();

        (answer.Ready, answer.Blocker).Should().Be((false, null));
        answer.Reason.Should().Contain("does not advertise");
        await indexes.Received(1).SyncIndexAsync(administrator.Id, index.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_switched_off_plugin_list_is_not_reported_as_loading()
    {
        FreshHomeWithARunningPool();
        var index = OfficialIndex();
        index.UpdateSettings(index.Name, index.Priority, null, enabled: false);
        db.SaveChanges();

        (await CheckAsync()).Blocker.Should().BeNull();
    }

    [Fact]
    public async Task With_managed_indexes_the_declared_official_index_is_synced_and_not_the_stored_one()
    {
        FreshHomeWithARunningPool();
        var stored = OfficialIndex();
        stored.MarkSyncSuccess(null, null, Now);
        RepositoryOf(stored, "matter").MarkSyncSuccess(Now);
        db.SaveChanges();
        var official = DeclaredIndexes.Index("reeve-index");
        declared = new DeclaredIndexes(official);

        await CheckAsync();

        await indexes.Received(1).SyncIndexAsync(administrator.Id, official.Id, Arg.Any<CancellationToken>());
        await indexes.ReceivedWithAnyArgs(1).SyncIndexAsync(default, default, default);
    }

    [Fact]
    public async Task With_the_declared_official_index_disabled_the_answer_says_it_is_not_configured()
    {
        FreshHomeWithARunningPool();
        OfficialIndex();
        declared = new DeclaredIndexes(DeclaredIndexes.Index("reeve-index") with { Enabled = false });

        var answer = await CheckAsync();

        answer.Reason.Should().Contain("not configured");
        await indexes.DidNotReceiveWithAnyArgs().SyncIndexAsync(default, default, default);
    }

    private void FreshHomeWithARunningPool()
    {
        db.PluginInstallations.RemoveRange(db.PluginInstallations);
        Pool("garage", isDefault: true);
        clients.Connect("garage");
    }

    private ResourceIndex OfficialIndex()
    {
        var index = new ResourceIndex(
            Guid.NewGuid(), "Official", "https://example.test/reeve-index/index.json", "main", 0, null, administrator.Id, Now);
        db.ResourceIndexes.Add(index);
        db.SaveChanges();
        return index;
    }

    private PluginRepository RepositoryOf(ResourceIndex index, string name)
    {
        var repository = new PluginRepository(
            Guid.NewGuid(), $"ghcr.io/example/{name}", name, null, isEnabled: true, PluginRepositoryProvider.Oci,
            administrator.Id, Now, ownerIndexId: index.Id);
        db.PluginRepositories.Add(repository);
        return repository;
    }

    private Task<DemoContentPreflightResponse> CheckAsync() =>
        new DemoContentPreflight(db, null!, indexes, declared, workloads,
            HostRuntimeVersion.Current, () => clients, NullLogger<DemoContentPreflight>.Instance).CheckAsync(CancellationToken.None);

    private void Pool(string id, bool isDefault)
    {
        var pool = new PluginPool(id, char.ToUpperInvariant(id[0]) + id[1..], "hash", Now);
        if (isDefault)
        {
            pool.MakeDefault();
        }

        db.PluginPools.Add(pool);
        db.SaveChanges();
    }
}

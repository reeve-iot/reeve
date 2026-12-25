using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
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

    public DemoContentPreflightPoolTests()
    {
        workloads.FindBlockerAsync(default, default!, default).ReturnsForAnyArgs((string?)null);
        var administrator = new User(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Active, true);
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

    private Task<DemoContentPreflightResponse> CheckAsync() =>
        new DemoContentPreflight(db, null!, Substitute.For<IResourceIndexService>(), workloads,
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

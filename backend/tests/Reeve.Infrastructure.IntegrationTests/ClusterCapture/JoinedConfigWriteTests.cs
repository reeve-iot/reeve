using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class JoinedConfigWriteTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    [Fact]
    public async Task A_config_write_joining_an_unadopted_transaction_is_refused_and_appends_nothing()
    {
        var before = await world.HighestSeqAsync();
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var outer = await db.Database.BeginTransactionAsync();

        var write = () => scope.ServiceProvider.GetRequiredService<IConfigChangeWriter>()
            .WriteAsync([new ChangeEntry("oidc")], () => Task.CompletedTask, CancellationToken.None);

        await write.Should().ThrowAsync<InvalidOperationException>();
        await outer.CommitAsync();
        (await world.EntriesAfterAsync(before)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_removal_joining_an_unadopted_transaction_is_refused()
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var changeLog = scope.ServiceProvider.GetRequiredService<IChangeLog>();
        await using var outer = await db.Database.BeginTransactionAsync();

        var run = () => LogicalDeviceRemoval.RunAtomicallyAsync(
            db, changeLog, () => Task.FromResult<IReadOnlyCollection<ChangeEntry>>([new ChangeEntry("matter_bridge", Guid.NewGuid().ToString())]),
            CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
    }
}

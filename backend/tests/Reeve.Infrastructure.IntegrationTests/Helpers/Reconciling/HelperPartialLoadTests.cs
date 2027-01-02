using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Changes;

namespace Reeve.Infrastructure.IntegrationTests.Helpers.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class HelperPartialLoadTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    private readonly PartedGroupRig<HelperRows> rig = new(ConfigGroup.Helpers, HelperStateLoader.Parts);
    private readonly Guid helperId = Guid.NewGuid();

    public async ValueTask InitializeAsync()
    {
        var db = rig.Db;
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        db.Helpers.Add(new Helper(helperId, HelperType.Boolean, "armed", "Armed", "false", "{}", null, userId, Now));
        db.HelperExpressionDependencies.Add(new HelperExpressionDependency(Guid.NewGuid(), helperId, "helper:vacation", Now));
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public Task A_deleted_helper_takes_its_dependencies() => rig.AssertPartialEqualsFullAsync(async () =>
    {
        rig.Db.Helpers.Remove(await rig.Db.Helpers.SingleAsync(row => row.Id == helperId));
        await rig.Db.SaveChangesAsync();
    });
}

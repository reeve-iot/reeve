using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Live;

namespace Reeve.Api.IntegrationTests.Configuration.Live;

[Collection("IntegrationTests")]
public sealed class PluginConfigGroupLoadTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_load_after_a_commit_holds_the_row_and_keeps_the_instances()
    {
        await factory.ResetDatabaseAsync();
        var database = factory.Services.GetRequiredService<ConfigurationDatabase>();
        var typeId = $"acme-{Guid.NewGuid():N}";
        var before = PluginConfigGroup.Build(await database.ReadAsync(PluginConfigGroup.LoadAsync, CancellationToken.None), null);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginGrants.Add(new PluginGrant(Guid.NewGuid(), typeId, ["devices.read"], [], [], DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var after = PluginConfigGroup.Build(await database.ReadAsync(PluginConfigGroup.LoadAsync, CancellationToken.None), before);

        after.Grants.Types.Should().ContainKey(typeId);
        after.Instances.Should().BeSameAs(before.Instances);
    }
}

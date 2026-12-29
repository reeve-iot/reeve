using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;
using Xunit;
using Services = Reeve.Infrastructure.Tests.Repositories.RepositoryCredentialAttachWiringTests;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class RepositoryChangesStartDueSyncsTests : IDisposable
{
    private readonly ReeveDbContext db = Services.InMemoryDb();
    private readonly IRepositorySyncs syncs = Substitute.For<IRepositorySyncs>();
    private readonly Guid actorId = Guid.NewGuid();

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_new_plugin_repository_is_synced_at_once()
    {
        await Services.Plugins(db, syncs).AddRepositoryAsync(actorId, new AddPluginRepositoryRequest("acme/plugins", "Plugins", null, "GitHub"));

        await syncs.Received(1).StartDueAsync();
    }

    [Fact]
    public async Task A_blueprint_repository_is_synced_at_once_when_it_is_added_and_when_it_is_enabled_again()
    {
        var service = Services.Blueprints(db, syncs);

        var added = await service.AddRepositoryAsync(
            actorId, new AddBlueprintRepositoryRequest("Blueprints", "https://github.com/acme/blueprints", "main", "Community"));
        await syncs.Received(1).StartDueAsync();

        await service.UpdateRepositoryAsync(actorId, added.Id, new UpdateBlueprintRepositoryRequest(null, null, null, null, Enabled: true));
        await syncs.Received(2).StartDueAsync();
    }

    [Fact]
    public async Task A_widget_repository_is_synced_at_once_when_it_is_added_and_when_it_is_enabled_again()
    {
        var service = Services.Widgets(db, syncs);

        var added = await service.AddRepositoryAsync(
            actorId, new AddWidgetRepositoryRequest("Widgets", "https://github.com/acme/widgets", "main", "Community", Provider: "Release"));
        await syncs.Received(1).StartDueAsync();

        await service.UpdateRepositoryAsync(actorId, added.Id, new UpdateWidgetRepositoryRequest(null, null, null, null, Enabled: true));
        await syncs.Received(2).StartDueAsync();
    }

    [Fact]
    public async Task The_repositories_of_an_index_are_synced_at_once_when_it_is_enabled_again()
    {
        var index = new ResourceIndex(
            Guid.NewGuid(), "Acme", "https://github.com/acme/index.json", "main", 0, null, actorId, DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();

        await Services.Indexes(db, syncs).UpdateIndexAsync(actorId, index.Id, new UpdateResourceIndexRequest(null, null, null, null, null, null, Enabled: true));

        await syncs.Received(1).StartDueAsync();
    }
}

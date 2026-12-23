using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Reconciling;

namespace Reeve.Infrastructure.IntegrationTests.Repositories;

[Collection("InfrastructureIntegration")]
public sealed class IndexesConfigGroupTests
{
    [Fact]
    public async Task An_index_edit_is_in_the_record_the_next_load_builds_from_the_database()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(An_index_edit_is_in_the_record_the_next_load_builds_from_the_database)}-{Guid.NewGuid():N}");
        var index = new ResourceIndex(Guid.NewGuid(), "Acme", "https://acme.example.org/index.json", "main", 3, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();
        (await LoadAsync(db)).Indexes.Should().ContainSingle().Which.Should().Be(
            new IndexConfig(index.Id, "Acme", "https://acme.example.org/index.json", "main", 3, true, null));

        index.UpdateSettings("Acme renamed", 9, null, enabled: false);
        await db.SaveChangesAsync();

        (await LoadAsync(db)).Indexes.Should().ContainSingle().Which.Should().Be(
            new IndexConfig(index.Id, "Acme renamed", "https://acme.example.org/index.json", "main", 9, false, null));
    }

    private static Task<IndexesConfig> LoadAsync(ReeveDbContext source) =>
        SnapshotPass.ReadAsync(source, db => IndexesConfigGroup.LoadAsync(db, CancellationToken.None));
}

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class RetiredSignatureRelevanceTests
{
    private const string TypeId = "acme.agent";
    private readonly InMemoryDatabaseRoot root = new();

    [Fact]
    public async Task A_version_whose_update_ends_while_the_installed_ones_are_read_still_counts()
    {
        var store = Guid.NewGuid().ToString();
        var repository = Guid.NewGuid();
        var at = DateTimeOffset.UnixEpoch;
        await using (var seed = Context(store))
        {
            seed.PluginGrants.Add(new PluginGrant(repository, TypeId, [], [], [], at, installedVersion: "1.0.0"));
            seed.PluginOperations.Add(new PluginOperation(
                PluginOperationKind.Update, TypeId, repository, "1.0.0", "2.0.0", Guid.NewGuid(), "replica-1", at));
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var reading = Context(store, new CloseOnFirstGrantRead(() =>
        {
            using var other = Context(store);
            other.PluginOperations.Single().Conclude(PluginOperationOutcome.Completed, null, null, at);
            other.SaveChanges();
        }));

        var versions = await RetiredSignatureRelevance.InstalledVersionsAsync(reading, repository, TestContext.Current.CancellationToken);

        versions.Should().BeEquivalentTo("1.0.0", "2.0.0");
    }

    private ReeveDbContext Context(string store, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(store, root).AddInterceptors(interceptors).Options);

    private sealed class CloseOnFirstGrantRead(Action close) : IMaterializationInterceptor
    {
        private bool closed;

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is PluginGrant && !closed)
            {
                closed = true;
                close();
            }

            return entity;
        }
    }
}

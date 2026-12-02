using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PluginTypeDescriptorStoreTests
{
    private const string Hash = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";
    private const string TypeId = "acme.fixture";

    private readonly string database = "descriptor_store_" + Guid.NewGuid().ToString("N");
    private readonly RecordingLogger<PluginTypeDescriptorStore> logger = new();

    private static PluginTypeDescriptor Descriptor(string displayName = "Acme fixture") =>
        new(TypeId, displayName, "A plugin used by the tests.", PluginCategory.InputOutput, [], [], ["devices.read"], ["Switch"], ["example.org"], null, false, []);

    private PluginTypeDescriptorStore Store() =>
        new(ScopeFactory(), new FakeTimeProvider(), logger);

    private ReeveDbContext Db() => new(Options());

    private IServiceScopeFactory ScopeFactory()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new ReeveDbContext(Options()));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private DbContextOptions<ReeveDbContext> Options() =>
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(database)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    [Fact]
    public async Task A_descriptor_is_found_only_for_the_pool_that_produced_it()
    {
        var store = Store();
        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        var fromItsPool = await store.FindAsync(PoolIds.Default, TypeId, Hash, CancellationToken.None);
        var fromAnotherPool = await store.FindAsync("isolated", TypeId, Hash, CancellationToken.None);

        fromItsPool.Should().BeEquivalentTo(Descriptor());
        fromAnotherPool.Should().BeNull();
    }

    [Fact]
    public async Task Two_pools_keep_their_own_rows_for_one_type_and_hash()
    {
        var store = Store();
        await store.SaveAsync(PoolIds.Default, Descriptor("From the default pool"), Hash, CancellationToken.None);
        await store.SaveAsync("isolated", Descriptor("From the isolated pool"), Hash, CancellationToken.None);

        (await store.FindAsync(PoolIds.Default, TypeId, Hash, CancellationToken.None))!.DisplayName.Should().Be("From the default pool");
        (await store.FindAsync("isolated", TypeId, Hash, CancellationToken.None))!.DisplayName.Should().Be("From the isolated pool");
        await using var db = Db();
        (await db.PluginTypeDescriptorRecords.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task A_row_that_does_not_deserialize_is_a_miss_and_is_replaced()
    {
        await using (var db = Db())
        {
            db.PluginTypeDescriptorRecords.Add(new PluginTypeDescriptorRecord
            {
                PoolId = PoolIds.Default,
                PluginTypeId = TypeId,
                AssemblySha256 = Hash,
                Build = PoolBuild.Current,
                DescriptorJson = "[]",
                CreatedAtUtc = DateTimeOffset.UnixEpoch,
            });
            await db.SaveChangesAsync();
        }

        var store = Store();
        var found = await store.FindAsync(PoolIds.Default, TypeId, Hash, CancellationToken.None);

        found.Should().BeNull();
        var warning = logger.Logged.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain(PoolIds.Default).And.Contain(TypeId).And.Contain(Hash);

        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        (await store.FindAsync(PoolIds.Default, TypeId, Hash, CancellationToken.None)).Should().BeEquivalentTo(Descriptor());
        await using var after = Db();
        var row = await after.PluginTypeDescriptorRecords.AsNoTracking().SingleAsync();
        JsonSerializer.Deserialize(row.DescriptorJson, PoolPluginJson.Default.PluginTypeDescriptor).Should().BeEquivalentTo(Descriptor());
    }
}

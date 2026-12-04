using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginTypeDescriptorStoreTests
{
    private const string Hash = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    private static PluginTypeDescriptor Descriptor(string typeId = "acme.fixture") => new(
        typeId,
        new PluginFactoryDescriptor(
        "Acme fixture",
        "A plugin used by the tests.",
        PluginCategory.InputOutput,
        [
            new PluginConfigField("mode", "Mode", PluginConfigFieldType.Select, true, false, "fast", "How it runs")
            {
                Options = [new PluginConfigFieldOption("fast", "Fast"), new PluginConfigFieldOption("slow", "Slow")],
            },
            new PluginConfigField("token", "Token", PluginConfigFieldType.Password, false, true, null, null),
        ],
        [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["service"] = "_acme._tcp" }, null)],
        ["devices.read"],
        ["Switch"],
        ["example.org"],
        null,
        false),
        new PluginPartsDescriptor([], [], []));

    private static PluginTypeDescriptorRecord OtherBuildRow(PluginTypeDescriptor descriptor) => new()
    {
        PoolId = PoolIds.Default,
        PluginTypeId = "acme.fixture",
        AssemblySha256 = Hash,
        Build = PoolBuild.Current + "-other",
        DescriptorJson = JsonSerializer.Serialize(descriptor, PoolPluginJson.Default.PluginTypeDescriptor),
        CreatedAtUtc = DateTimeOffset.UnixEpoch,
    };

    private sealed class RecordingLogger : ILogger<PluginTypeDescriptorStore>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static async Task<(ReeveDbContext Db, PluginTypeDescriptorStore Store)> StartAsync(string name) =>
        await StartAsync(name, new RecordingLogger());

    private static async Task<(ReeveDbContext Db, PluginTypeDescriptorStore Store)> StartAsync(string name, RecordingLogger logger)
    {
        var db = await TestDbContextFactory.CreateAsync(name);
        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(name, ensureFresh: false));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return (db, new PluginTypeDescriptorStore(scopes, new FakeTimeProvider(), logger));
    }

    [Fact]
    public async Task A_saved_descriptor_is_found_by_type_and_hash()
    {
        var (db, store) = await StartAsync(nameof(A_saved_descriptor_is_found_by_type_and_hash));
        await using var _ = db;
        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        var found = await store.FindAsync(PoolIds.Default, "acme.fixture", Hash, CancellationToken.None);

        found.Should().BeEquivalentTo(Descriptor());
        found!.Factory!.ConfigurationSchema[0].Options.Should().BeEquivalentTo(
            [new PluginConfigFieldOption("fast", "Fast"), new PluginConfigFieldOption("slow", "Slow")]);
    }

    [Fact]
    public async Task The_type_id_is_matched_ignoring_case()
    {
        var (db, store) = await StartAsync(nameof(The_type_id_is_matched_ignoring_case));
        await using var _ = db;
        await store.SaveAsync(PoolIds.Default, Descriptor("Acme.Fixture"), Hash, CancellationToken.None);

        var found = await store.FindAsync(PoolIds.Default, "ACME.FIXTURE", Hash, CancellationToken.None);

        found.Should().BeEquivalentTo(Descriptor("Acme.Fixture"));
    }

    [Fact]
    public async Task A_different_hash_is_a_miss()
    {
        var (db, store) = await StartAsync(nameof(A_different_hash_is_a_miss));
        await using var _ = db;
        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        var found = await store.FindAsync(PoolIds.Default, "acme.fixture", new string('a', 64), CancellationToken.None);

        found.Should().BeNull();
    }

    [Fact]
    public async Task A_row_of_another_build_is_a_miss()
    {
        var (db, store) = await StartAsync(nameof(A_row_of_another_build_is_a_miss));
        await using var _ = db;
        db.PluginTypeDescriptorRecords.Add(OtherBuildRow(Descriptor()));
        await db.SaveChangesAsync();

        var found = await store.FindAsync(PoolIds.Default, "acme.fixture", Hash, CancellationToken.None);

        found.Should().BeNull();
    }

    [Fact]
    public async Task Two_builds_keep_their_own_rows_for_one_type_and_hash()
    {
        var (db, store) = await StartAsync(nameof(Two_builds_keep_their_own_rows_for_one_type_and_hash));
        await using var _ = db;
        db.PluginTypeDescriptorRecords.Add(OtherBuildRow(Descriptor() with { Factory = Descriptor().Factory! with { DisplayName = "Another build" } }));
        await db.SaveChangesAsync();

        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);
        var found = await store.FindAsync(PoolIds.Default, "acme.fixture", Hash, CancellationToken.None);

        found!.Factory!.DisplayName.Should().Be("Acme fixture");
        (await db.PluginTypeDescriptorRecords.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Saving_the_same_descriptor_twice_keeps_one_row_and_does_not_throw()
    {
        var (db, store) = await StartAsync(nameof(Saving_the_same_descriptor_twice_keeps_one_row_and_does_not_throw));
        await using var _ = db;
        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        var second = () => store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        await second.Should().NotThrowAsync();
        (await db.PluginTypeDescriptorRecords.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Two_concurrent_saves_of_one_key_both_complete()
    {
        var (db, store) = await StartAsync(nameof(Two_concurrent_saves_of_one_key_both_complete));
        await using var _ = db;

        await Task.WhenAll(
            store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None),
            store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None));

        (await db.PluginTypeDescriptorRecords.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_descriptor_is_found_only_for_the_pool_that_produced_it()
    {
        var (db, store) = await StartAsync(nameof(A_descriptor_is_found_only_for_the_pool_that_produced_it));
        await using var _ = db;
        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        (await store.FindAsync(PoolIds.Default, "acme.fixture", Hash, CancellationToken.None)).Should().NotBeNull();
        (await store.FindAsync("isolated", "acme.fixture", Hash, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_row_that_does_not_deserialize_is_a_miss_and_is_replaced()
    {
        var logger = new RecordingLogger();
        var (db, store) = await StartAsync(nameof(A_row_that_does_not_deserialize_is_a_miss_and_is_replaced), logger);
        await using var _ = db;
        var broken = OtherBuildRow(Descriptor());
        db.PluginTypeDescriptorRecords.Add(new PluginTypeDescriptorRecord
        {
            PoolId = PoolIds.Default,
            PluginTypeId = broken.PluginTypeId,
            AssemblySha256 = Hash,
            Build = PoolBuild.Current,
            DescriptorJson = "[]",
            CreatedAtUtc = DateTimeOffset.UnixEpoch,
        });
        await db.SaveChangesAsync();

        (await store.FindAsync(PoolIds.Default, "acme.fixture", Hash, CancellationToken.None)).Should().BeNull();
        var warning = logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain(PoolIds.Default).And.Contain("acme.fixture").And.Contain(Hash);
        await store.SaveAsync(PoolIds.Default, Descriptor(), Hash, CancellationToken.None);

        (await store.FindAsync(PoolIds.Default, "acme.fixture", Hash, CancellationToken.None)).Should().BeEquivalentTo(Descriptor());
        (await db.PluginTypeDescriptorRecords.AsNoTracking().CountAsync()).Should().Be(1);
    }
}

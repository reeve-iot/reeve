using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Changes;

internal sealed class PartedGroupRig<TRows> : IAsyncDisposable
    where TRows : class
{
    private static readonly JsonSerializerOptions Compared = new() { IncludeFields = true };

    private readonly ConfigGroup group;
    private readonly ConfigParts<ReeveDbContext, TRows> parts;
    private readonly List<ChangeSet> announced = [];

    public PartedGroupRig(ConfigGroup group, ConfigParts<ReeveDbContext, TRows> parts)
    {
        this.group = group;
        this.parts = parts;
        var changes = Substitute.For<IChangeChannel>();
        changes.PublishAsync(Arg.Any<ChangeSet>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            announced.Add(call.Arg<ChangeSet>());
            return Task.CompletedTask;
        });
        Db = WatchedDbContext.Create($"parted_{group}_{Guid.NewGuid():N}", changes);
    }

    public ReeveDbContext Db { get; }

    public async Task AssertPartialEqualsFullAsync(Func<Task> write)
    {
        var held = await ReadAsync(null, null);
        announced.Clear();

        await write();

        var changed = announced.Should().ContainSingle().Which.EntitiesOf(group);
        changed.Should().NotBeNull();
        var partial = await ReadAsync(held, changed);
        var full = await ReadAsync(null, null);
        Serialized(partial).Should().Be(Serialized(full));
        Serialized(full).Should().NotBe(Serialized(held));
    }

    public ValueTask DisposeAsync() => Db.DisposeAsync();

    private static string Serialized(TRows rows) => JsonSerializer.Serialize(rows, Compared);

    private async Task<TRows> ReadAsync(TRows? held, IReadOnlySet<Type>? changed)
    {
        await using var pass = await SnapshotPass.BeginAsync(Db);
        return await parts.ReadAsync(pass.Db, held, changed, CancellationToken.None);
    }
}

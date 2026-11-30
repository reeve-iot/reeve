using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class IntegrationSettingsStoreTypedValueTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly PluginCursor Cursor = new("page-7", 42, ["a", "b"]);

    private sealed class MemorySettingsStore : IIntegrationSettingsStore
    {
        private static readonly JsonSerializerOptions HostOptions = new(JsonSerializerDefaults.Web);
        public readonly Dictionary<(string, string), string> Rows = new();

        public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task SaveInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
        {
            Rows[(integrationKey, settingKey)] = JsonSerializer.Serialize(value, HostOptions);
            return Task.CompletedTask;
        }

        public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
            => Task.FromResult(Rows.TryGetValue((integrationKey, settingKey), out var json)
                ? JsonSerializer.Deserialize<TValue>(json, HostOptions)
                : default);
    }

    [Fact]
    public async Task A_value_written_with_generated_metadata_reads_back_through_the_reflection_overload()
    {
        IIntegrationSettingsStore store = new MemorySettingsStore();

        await store.SaveValueAsync("plugin", "cursor", Cursor, PluginJson.Default.PluginCursor, At, CancellationToken.None);
        var read = await store.GetValueAsync<PluginCursor>("plugin", "cursor", CancellationToken.None);

        read.Should().BeEquivalentTo(Cursor);
    }

    [Fact]
    public async Task A_value_written_through_the_reflection_overload_reads_back_with_generated_metadata()
    {
        IIntegrationSettingsStore store = new MemorySettingsStore();

        await store.SaveValueAsync("plugin", "cursor", Cursor, At, CancellationToken.None);
        var read = await store.GetValueAsync("plugin", "cursor", PluginJson.Default.PluginCursor, CancellationToken.None);

        read.Should().BeEquivalentTo(Cursor);
    }

    [Fact]
    public async Task Nothing_stored_reads_as_default_with_generated_metadata()
    {
        IIntegrationSettingsStore store = new MemorySettingsStore();

        var read = await store.GetValueAsync("plugin", "absent", PluginJson.Default.PluginCursor, CancellationToken.None);

        read.Should().BeNull();
    }
}

public sealed record PluginCursor(string Page, int Offset, IReadOnlyList<string> Seen);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PluginCursor))]
internal sealed partial class PluginJson : JsonSerializerContext
{
}

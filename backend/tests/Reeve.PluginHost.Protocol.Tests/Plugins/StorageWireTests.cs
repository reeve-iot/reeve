using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class StorageWireTests
{
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly Guid HandleId = Guid.Parse("7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    public static TheoryData<string> Samples => new(Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_storage_record_survives_the_wire(string name)
    {
        var (value, info) = Entries()[name];

        var json = JsonSerializer.Serialize(value, info);
        var read = JsonSerializer.Deserialize(json, info);

        read.Should().NotBeNull();
        JsonSerializer.Serialize(read, info).Should().Be(json);
    }

    [Fact]
    public void Bytes_travel_as_base64url_text()
    {
        byte[] bytes = [1, 2, 3, 250, 0xFB, 0xEF, 0xBE, 0xFF];
        var request = new StoragePutRequest(InstanceId, "key", bytes, true);

        var json = JsonSerializer.Serialize(request, PoolStorageJson.Default.StoragePutRequest);

        using var document = JsonDocument.Parse(json);
        var text = document.RootElement.GetProperty("data").GetString()!;
        text.Should().Be(Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        text.Should().MatchRegex("^[A-Za-z0-9_-]*$");
        json.Should().NotContain("\\");
        JsonSerializer.Deserialize(json, PoolStorageJson.Default.StoragePutRequest)!.Data.Should().Equal(bytes);
    }

    [Fact]
    public void The_worst_case_chunk_is_written_without_escapes_and_fits_a_frame_with_margin()
    {
        var worst = Enumerable.Range(0, StorageWireLimits.ChunkBytes).Select(index => new byte[] { 0xFB, 0xEF, 0xBE }[index % 3]).ToArray();

        var json = JsonSerializer.SerializeToUtf8Bytes(new StorageChunkResponse(worst, false), PoolStorageJson.Default.StorageChunkResponse);

        json.Length.Should().BeLessThan(PoolFrameCodec.MaxFrameBytes / 2);
        JsonSerializer.Deserialize(json, PoolStorageJson.Default.StorageChunkResponse)!.Data.Should().Equal(worst);
    }

    [Fact]
    public void Text_that_is_not_base64url_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","key":"k","data":"AQ+/!!","sensitive":false}""";

        var read = () => JsonSerializer.Deserialize(json, PoolStorageJson.Default.StoragePutRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void An_unknown_member_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","key":"k","extra":1}""";

        var read = () => JsonSerializer.Deserialize(json, PoolStorageJson.Default.StorageKeyRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_missing_member_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}"}""";

        var read = () => JsonSerializer.Deserialize(json, PoolStorageJson.Default.StorageKeyRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_null_for_a_non_nullable_member_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","key":null}""";
        var chunk = """{"data":null,"end":true}""";

        var readKey = () => JsonSerializer.Deserialize(json, PoolStorageJson.Default.StorageKeyRequest);
        var readChunk = () => JsonSerializer.Deserialize(chunk, PoolStorageJson.Default.StorageChunkResponse);

        readKey.Should().Throw<JsonException>();
        readChunk.Should().Throw<JsonException>();
    }

    internal static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolStorageJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info) where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var metadata = new StorageMetadataWire("a/b.bin", 42, At, At.AddMinutes(1));

        Add("key", new StorageKeyRequest(InstanceId, "a/b.bin"), json.StorageKeyRequest);
        Add("flag", new StorageFlagResponse(true), json.StorageFlagResponse);
        Add("metadata", metadata, json.StorageMetadataWire);
        Add("found", new StorageMetadataResponse(metadata), json.StorageMetadataResponse);
        Add("missing", new StorageMetadataResponse(null), json.StorageMetadataResponse);
        Add("limits", new StorageLimitsResponse(50L * 1024 * 1024), json.StorageLimitsResponse);
        Add("put", new StoragePutRequest(InstanceId, "k", [1, 2, 3], true), json.StoragePutRequest);
        Add("handle", new StorageHandleRequest(InstanceId, HandleId), json.StorageHandleRequest);
        Add("opened", new StorageReadOpenResponse(true, HandleId, 1024, [9, 8], false), json.StorageReadOpenResponse);
        Add("not-found", new StorageReadOpenResponse(false, null, null, [], true), json.StorageReadOpenResponse);
        Add("chunk", new StorageChunkResponse([4, 5, 6], true), json.StorageChunkResponse);
        Add("write-open", new StorageWriteOpenRequest(InstanceId, "k", 99, false), json.StorageWriteOpenRequest);
        Add("write-open-no-hint", new StorageWriteOpenRequest(InstanceId, "k", null, true), json.StorageWriteOpenRequest);
        Add("write-opened", new StorageWriteOpenResponse(HandleId), json.StorageWriteOpenResponse);
        Add("write-chunk", new StorageWriteChunkRequest(InstanceId, HandleId, [7, 7]), json.StorageWriteChunkRequest);
        Add("list-open", new StorageListOpenRequest(InstanceId, "a/"), json.StorageListOpenRequest);
        Add("list-open-all", new StorageListOpenRequest(InstanceId, null), json.StorageListOpenRequest);
        Add("page", new StorageListResponse(HandleId, ["a", "b"], false), json.StorageListResponse);
        Add("last-page", new StorageListResponse(null, [], true), json.StorageListResponse);
        return entries;
    }
}

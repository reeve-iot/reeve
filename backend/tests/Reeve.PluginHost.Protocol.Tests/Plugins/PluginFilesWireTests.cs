using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PluginFilesWireTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public void A_chunk_of_the_largest_size_fits_one_call()
    {
        var worst = Enumerable.Range(0, PluginFilesLimits.ChunkBytes).Select(index => new byte[] { 0xFB, 0xEF, 0xBE }[index % 3]).ToArray();

        var json = JsonSerializer.SerializeToUtf8Bytes(new PluginFileChunk(worst, false), PoolPluginJson.Default.PluginFileChunk);

        json.Length.Should().BeLessThan(PoolPayloadLimits.MaxEnvelopeBytes);
        JsonSerializer.Deserialize(json, PoolPluginJson.Default.PluginFileChunk)!.Data.Should().Equal(worst);
    }

    [Fact]
    public async Task A_list_of_the_largest_size_fits_one_call()
    {
        var list = ListOfSerializedSize(PluginFilesLimits.MaxListBytes);
        JsonSerializer.SerializeToUtf8Bytes(list, PoolPluginJson.Default.PluginFilesListResponse).Length
            .Should().Be(PluginFilesLimits.MaxListBytes);
        await using var pair = new LoopbackPair();
        pair.B.Handle(
            PluginFilesTargets.List,
            PoolPluginJson.Default.PluginFilesListRequest,
            PoolPluginJson.Default.PluginFilesListResponse,
            (_, _, _) => Task.FromResult(list));
        await pair.StartAsync();

        var answer = await pair.A.CallAsync(
            PluginFilesTargets.List,
            new PluginFilesListRequest("reeve.demo", "digest"),
            PoolPluginJson.Default.PluginFilesListRequest,
            PoolPluginJson.Default.PluginFilesListResponse,
            new PoolCallOptions(),
            CancellationToken.None).WaitAsync(HangGuard);

        answer.Files.Should().Equal(list.Files);
    }

    [Fact]
    public void A_request_written_without_the_digest_member_is_refused_and_one_with_a_null_digest_reads()
    {
        var describe = JsonSerializer.Serialize(new DescribeTypeRequest("/plugins/demo.dll", "reeve.demo", null), PoolPluginJson.Default.DescribeTypeRequest);
        var scope = JsonSerializer.Serialize(
            new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], null, 10_000, null),
            PoolPluginJson.Default.ScopeGrant);

        JsonSerializer.Deserialize(describe, PoolPluginJson.Default.DescribeTypeRequest)!.FilesDigest.Should().BeNull();
        JsonSerializer.Deserialize(scope, PoolPluginJson.Default.ScopeGrant)!.FilesDigest.Should().BeNull();
        var withoutDescribe = describe.Replace(",\"filesDigest\":null", string.Empty);
        var withoutScope = scope.Replace(",\"filesDigest\":null", string.Empty);
        withoutDescribe.Should().NotContain("filesDigest");
        withoutScope.Should().NotContain("filesDigest");
        var describeAct = () => JsonSerializer.Deserialize(withoutDescribe, PoolPluginJson.Default.DescribeTypeRequest);
        var scopeAct = () => JsonSerializer.Deserialize(withoutScope, PoolPluginJson.Default.ScopeGrant);
        describeAct.Should().Throw<JsonException>();
        scopeAct.Should().Throw<JsonException>();
    }

    private static PluginFilesListResponse ListOfSerializedSize(int size)
    {
        var path = new string('é', PluginFilesLimits.MaxPathChars);
        var sha = new string('a', 64);
        PluginFilesListResponse Of(IReadOnlyList<PluginFileEntry> files) => new(files);
        int Measure(IReadOnlyList<PluginFileEntry> files) =>
            JsonSerializer.SerializeToUtf8Bytes(Of(files), PoolPluginJson.Default.PluginFilesListResponse).Length;

        var files = new List<PluginFileEntry>();
        while (Measure([.. files, new PluginFileEntry(path, 1, sha)]) <= size)
        {
            files.Add(new PluginFileEntry(path, 1, sha));
        }

        var residue = size - Measure(files);
        var last = files[^1];
        files[^1] = last with { Sha256 = last.Sha256 + new string('a', residue) };
        return Of(files);
    }
}

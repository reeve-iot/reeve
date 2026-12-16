using System.Text.Json;
using Xunit;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Types;

internal static class BlockRig
{
    public static JsonElement Json(string rawJson) => JsonElement.Parse(rawJson);

    public static BlockExecuteRequest Request(string blockTypeId, params (string Name, string RawJson)[] inputs) =>
        new(
            blockTypeId,
            inputs.ToDictionary(input => input.Name, input => Json(input.RawJson)),
            "node-1",
            Guid.NewGuid(),
            Guid.NewGuid(),
            [],
            null,
            null,
            DateTimeOffset.UnixEpoch);

    public static BlockExecuteRequest Typed(this BlockExecuteRequest request, params (string Name, string Declaration)[] types) =>
        request with { InputTypes = types.ToDictionary(type => type.Name, type => type.Declaration, StringComparer.Ordinal) };

    public static Task<BlockExecuteResponse> ExecuteBlockAsync(this PoolRig rig, Guid bindingId, BlockExecuteRequest request, CancellationToken cancellationToken = default) =>
        rig.Pair.A.CallAsync(
            BlockTargets.Execute,
            request,
            PoolPluginJson.Default.BlockExecuteRequest,
            PoolPluginJson.Default.BlockExecuteResponse,
            null,
            new Dictionary<string, string> { [PoolRequestMeta.Binding] = bindingId.ToString("N") },
            cancellationToken);

    public static async Task<Guid> OpenBlockScopeAsync(this PoolRig rig, string assemblySha256 = "sha-1")
    {
        var bindingId = Guid.NewGuid();
        await rig.OpenScopeAsync(bindingId, assemblySha256);
        return bindingId;
    }

    public static async Task<IReadOnlyDictionary<string, JsonElement>> OutputsAsync(this PoolRig rig, Guid bindingId, BlockExecuteRequest request, CancellationToken cancellationToken = default) =>
        (await rig.ExecuteBlockAsync(bindingId, request, cancellationToken)).Outputs;

    public static async Task<PoolCallException> FailureAsync(this PoolRig rig, Guid bindingId, BlockExecuteRequest request) =>
        await Assert.ThrowsAsync<PoolCallException>(() => rig.ExecuteBlockAsync(bindingId, request));
}

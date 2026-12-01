using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Session;

public sealed record PoolRequestContext(string Target, IReadOnlyDictionary<string, string> Meta);

public delegate Task<JsonElement> PoolRequestHandler(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken);

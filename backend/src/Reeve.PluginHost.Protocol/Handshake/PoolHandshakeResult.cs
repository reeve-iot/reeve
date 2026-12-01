using Reeve.PluginHost.Protocol.Messages;

namespace Reeve.PluginHost.Protocol.Handshake;

public sealed record PoolHandshakeResult(bool Accepted, PoolHello? Hello, string? Refusal);

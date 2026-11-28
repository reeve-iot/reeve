using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Cluster;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public static class MatterBridgeLinkAsk
{
    public const string Type = "matter-bridge-link";

    public const string HolderAction = "holder";

    public static readonly TimeSpan VerbBudget = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan HolderBudget = TimeSpan.FromSeconds(2);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

[JsonConverter(typeof(JsonStringEnumConverter<MatterBridgeLinkResult>))]
public enum MatterBridgeLinkResult
{
    Confirmed,
    NotConnected,
    NotOwner,
    Unconfirmed,
    Holder,
    NoHolder,
}

public sealed record MatterBridgeLinkAnswer(
    MatterBridgeLinkResult Result,
    MatterBridgeCommissioningState? State = null,
    string? HolderReplicaId = null);

public sealed record MatterBridgeLinkReply(AskOutcome Outcome, MatterBridgeLinkAnswer? Answer);

public enum MatterBridgeHolderKind
{
    None,

    Here,

    Elsewhere,

    Undetermined,
}

public sealed record MatterBridgeLinkHolder(MatterBridgeHolderKind Kind, string? ReplicaId = null)
{
    public static readonly MatterBridgeLinkHolder None = new(MatterBridgeHolderKind.None);
    public static readonly MatterBridgeLinkHolder Here = new(MatterBridgeHolderKind.Here);
    public static readonly MatterBridgeLinkHolder Undetermined = new(MatterBridgeHolderKind.Undetermined);
}

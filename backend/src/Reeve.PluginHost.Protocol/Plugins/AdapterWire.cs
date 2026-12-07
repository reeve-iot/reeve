using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class AdapterTargets
{
    public const string Discovered = "plugin.adapter.discovered";
    public const string State = "plugin.adapter.state";
    public const string DataFrame = "plugin.adapter.data-frame";
    public const string Observe = "plugin.adapter.observe";
    public const string Gap = "plugin.adapter.gap";
    public const string CheckpointCreate = "plugin.adapter.checkpoint.create";
    public const string CheckpointRestore = "plugin.adapter.checkpoint.restore";
}

[JsonConverter(typeof(StrictStringEnumConverter<ObservationGapReasonWire>))]
public enum ObservationGapReasonWire
{
    ColdStart,
    SequenceJump,
    TrimmedPast,
    ChainBroken,
    SessionEndedUnclean,
    EntryTooLarge,
    WriterOverflow,
    WriterPaused,
    ReaderOverflow,
    RedisRestarted,
    OwnerIncomplete,
    NotReplicated,
    ObserverFailed,
}

public sealed record AdapterMessageRequest(Guid InstanceId, JsonElement Message)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InstanceId = ").Append(InstanceId);
        return true;
    }
}

public sealed record AdapterDataFrameRequest(Guid InstanceId, string DataKind, string PayloadJson)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InstanceId = ").Append(InstanceId)
            .Append(", DataKind = ").Append(DataKind)
            .Append(", PayloadLength = ").Append(PayloadJson.Length);
        return true;
    }
}

public sealed record ObservationWire(
    WorkloadInstanceRef Instance,
    Guid SessionId,
    long Sequence,
    string FrameKind,
    string PayloadJson,
    string MessageId,
    DateTimeOffset ReceivedAtUtc)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Instance = ").Append(Instance)
            .Append(", SessionId = ").Append(SessionId)
            .Append(", Sequence = ").Append(Sequence)
            .Append(", FrameKind = ").Append(FrameKind)
            .Append(", MessageId = ").Append(MessageId)
            .Append(", ReceivedAtUtc = ").Append(ReceivedAtUtc.ToString("O"))
            .Append(", PayloadLength = ").Append(PayloadJson.Length);
        return true;
    }
}

public sealed record ObserveRequest(Guid InstanceId, ObservationWire Observation);

public sealed record ObservationGapRequest(Guid InstanceId, WorkloadInstanceRef Instance, ObservationGapReasonWire Reason);

public sealed record CheckpointRequest(Guid InstanceId, WorkloadInstanceRef Instance);

public sealed record CheckpointWire(string Json, bool Complete)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("JsonLength = ").Append(Json.Length).Append(", Complete = ").Append(Complete);
        return true;
    }
}

public sealed record CheckpointAnswer(CheckpointWire? Checkpoint);

public sealed record CheckpointRestoreRequest(Guid InstanceId, WorkloadInstanceRef Instance, string CheckpointJson)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InstanceId = ").Append(InstanceId)
            .Append(", Instance = ").Append(Instance)
            .Append(", CheckpointLength = ").Append(CheckpointJson.Length);
        return true;
    }
}

public static class AdapterObservationWireMapping
{
    public static ObservationWire ToWire(AdapterObservation observation) =>
        new(observation.Instance, observation.SessionId, observation.Sequence, observation.FrameKind, observation.PayloadJson, observation.MessageId, observation.ReceivedAtUtc);

    public static AdapterObservation ToSdk(ObservationWire observation) =>
        new(observation.Instance, observation.SessionId, observation.Sequence, observation.FrameKind, observation.PayloadJson, observation.MessageId, observation.ReceivedAtUtc);

    public static CheckpointWire ToWire(AdapterObservationCheckpoint checkpoint) => new(checkpoint.Json, checkpoint.Complete);

    public static AdapterObservationCheckpoint ToSdk(CheckpointWire checkpoint) => new(checkpoint.Json, checkpoint.Complete);

    public static ObservationGapReasonWire ToWire(ObservationGapReason reason) => reason switch
    {
        ObservationGapReason.ColdStart => ObservationGapReasonWire.ColdStart,
        ObservationGapReason.SequenceJump => ObservationGapReasonWire.SequenceJump,
        ObservationGapReason.TrimmedPast => ObservationGapReasonWire.TrimmedPast,
        ObservationGapReason.ChainBroken => ObservationGapReasonWire.ChainBroken,
        ObservationGapReason.SessionEndedUnclean => ObservationGapReasonWire.SessionEndedUnclean,
        ObservationGapReason.EntryTooLarge => ObservationGapReasonWire.EntryTooLarge,
        ObservationGapReason.WriterOverflow => ObservationGapReasonWire.WriterOverflow,
        ObservationGapReason.WriterPaused => ObservationGapReasonWire.WriterPaused,
        ObservationGapReason.ReaderOverflow => ObservationGapReasonWire.ReaderOverflow,
        ObservationGapReason.RedisRestarted => ObservationGapReasonWire.RedisRestarted,
        ObservationGapReason.OwnerIncomplete => ObservationGapReasonWire.OwnerIncomplete,
        ObservationGapReason.NotReplicated => ObservationGapReasonWire.NotReplicated,
        ObservationGapReason.ObserverFailed => ObservationGapReasonWire.ObserverFailed,
        _ => throw new InvalidOperationException("The observation gap reason is not one the protocol carries."),
    };

    public static ObservationGapReason ToSdk(ObservationGapReasonWire reason) => reason switch
    {
        ObservationGapReasonWire.ColdStart => ObservationGapReason.ColdStart,
        ObservationGapReasonWire.SequenceJump => ObservationGapReason.SequenceJump,
        ObservationGapReasonWire.TrimmedPast => ObservationGapReason.TrimmedPast,
        ObservationGapReasonWire.ChainBroken => ObservationGapReason.ChainBroken,
        ObservationGapReasonWire.SessionEndedUnclean => ObservationGapReason.SessionEndedUnclean,
        ObservationGapReasonWire.EntryTooLarge => ObservationGapReason.EntryTooLarge,
        ObservationGapReasonWire.WriterOverflow => ObservationGapReason.WriterOverflow,
        ObservationGapReasonWire.WriterPaused => ObservationGapReason.WriterPaused,
        ObservationGapReasonWire.ReaderOverflow => ObservationGapReason.ReaderOverflow,
        ObservationGapReasonWire.RedisRestarted => ObservationGapReason.RedisRestarted,
        ObservationGapReasonWire.OwnerIncomplete => ObservationGapReason.OwnerIncomplete,
        ObservationGapReasonWire.NotReplicated => ObservationGapReason.NotReplicated,
        ObservationGapReasonWire.ObserverFailed => ObservationGapReason.ObserverFailed,
        _ => throw new InvalidOperationException("The observation gap reason is not one the protocol carries."),
    };
}

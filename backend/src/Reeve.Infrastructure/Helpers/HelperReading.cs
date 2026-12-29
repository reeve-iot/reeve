using Orleans;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Helpers;

[GenerateSerializer, Immutable, Alias("reeve.helpers.HelperReading")]
public sealed record HelperReading(
    [property: Id(0)] HelperType Type,
    [property: Id(1)] string? ResultType,
    [property: Id(2)] string ValueJson,
    [property: Id(3)] DateTimeOffset UpdatedAtUtc,
    [property: Id(4)] HelperEvaluationStatus Status,
    [property: Id(5)] string? Detail,
    [property: Id(6)] DateTimeOffset? StatusChangedAtUtc,
    [property: Id(7)] long Version);

[GenerateSerializer, Immutable, Alias("reeve.helpers.HelperChange")]
public sealed record HelperChange(
    [property: Id(0)] string Name,
    [property: Id(1)] Guid? AttachedDeviceId,
    [property: Id(2)] string PreviousValue,
    [property: Id(3)] string NewValue,
    [property: Id(4)] DateTimeOffset CapturedAtUtc);

[GenerateSerializer, Immutable, Alias("reeve.helpers.HelperAnswer")]
public abstract record HelperAnswer
{
    private protected HelperAnswer()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.helpers.HelperAnswer.Held")]
    public sealed record Held(
        [property: Id(0)] HelperReading Reading, [property: Id(1)] HelperChange? Unannounced = null) : HelperAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.helpers.HelperAnswer.Unknown")]
    public sealed record Unknown : HelperAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.helpers.HelperAnswer.NotACounter")]
    public sealed record NotACounter([property: Id(0)] string Name, [property: Id(1)] HelperType Type) : HelperAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.helpers.HelperAnswer.InvalidValue")]
    public sealed record InvalidValue([property: Id(0)] string Message) : HelperAnswer;
}

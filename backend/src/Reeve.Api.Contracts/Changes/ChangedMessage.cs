using System.Text.Json.Serialization;

namespace Reeve.Api.Contracts.Changes;

public sealed record ChangedMessage(
    ChangeKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<Guid>? Ids = null);

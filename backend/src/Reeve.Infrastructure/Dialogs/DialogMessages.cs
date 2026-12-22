using Orleans;

namespace Reeve.Infrastructure.Dialogs;

[GenerateSerializer, Immutable, Alias("reeve.dialogs.DialogOpening")]
public sealed record DialogOpening(
    [property: Id(0)] string Kind,
    [property: Id(1)] Guid UserId,
    [property: Id(2)] string StateJson,
    [property: Id(3)] TimeSpan Lifetime);

[GenerateSerializer, Alias("reeve.dialogs.DialogAccess")]
public enum DialogAccess
{
    Gone,
    NotYours,
    Busy,
    Granted,
}

[GenerateSerializer, Immutable, Alias("reeve.dialogs.DialogTurn")]
public sealed record DialogTurn(
    [property: Id(0)] DialogAccess Access,
    [property: Id(1)] string TurnId = "",
    [property: Id(2)] string StateJson = "");

[GenerateSerializer, Immutable, Alias("reeve.dialogs.DialogView")]
public sealed record DialogView(
    [property: Id(0)] DialogAccess Access,
    [property: Id(1)] string StateJson = "");

namespace Reeve.Mobile.Core.Services.ActionFlows;

public sealed record ClientValueRequest(string Kind, string Title, IReadOnlyDictionary<string, string> Hints);

public sealed record ClientValueChoice(string Title, string Detail);

public interface IClientValueChooser
{
    Task<int?> PickAsync(string title, string message, IReadOnlyList<ClientValueChoice> choices, CancellationToken ct);

    Task<bool> ConfirmAsync(string title, string message, string accept, string cancel, CancellationToken ct);
}

public interface IClientValueFulfiller
{
    string Kind { get; }

    string? WaitingText { get; }

    Task<ClientValueOutcome> FulfilAsync(ClientValueRequest request, IClientValueChooser chooser, CancellationToken ct);
}

public interface IPlatformPromptSource
{
    bool IsPromptShowing { get; }
}

public sealed class ClientValueOutcome
{
    private ClientValueOutcome(ClientValueOutcomeKind kind, string? value, string? message)
    {
        Kind = kind;
        Value = value;
        Message = message;
    }

    public ClientValueOutcomeKind Kind { get; }

    public string? Value { get; }

    public string? Message { get; }

    public static ClientValueOutcome Supplied(string value) => new(ClientValueOutcomeKind.Supplied, value, null);

    public static ClientValueOutcome Declined() => new(ClientValueOutcomeKind.Declined, null, null);

    public static ClientValueOutcome Unavailable(string message) => new(ClientValueOutcomeKind.Unavailable, null, message);

    public static ClientValueOutcome NothingToOffer(string message) => new(ClientValueOutcomeKind.NothingToOffer, null, message);

    public override string ToString() => $"ClientValueOutcome({Kind})";
}

public enum ClientValueOutcomeKind
{
    Supplied,
    Declined,
    Unavailable,
    NothingToOffer,
}

public sealed class ClientValueFulfillerRegistry(IEnumerable<IClientValueFulfiller> fulfillers)
{
    private readonly Dictionary<string, IClientValueFulfiller> byKind =
        fulfillers.ToDictionary(fulfiller => fulfiller.Kind, StringComparer.Ordinal);

    public bool IsPlatformPromptShowing => byKind.Values.OfType<IPlatformPromptSource>().Any(source => source.IsPromptShowing);

    public bool Supports(string? capability) => capability is not null && byKind.ContainsKey(capability);

    public IClientValueFulfiller? Find(string? kind) => kind is not null && byKind.TryGetValue(kind, out var fulfiller) ? fulfiller : null;
}

namespace Reeve.Infrastructure.Dialogs;

internal sealed class Dialog(DialogOpening opening, TimeProvider time)
{
    private string stateJson = opening.StateJson;
    private string? turnId;
    private DateTimeOffset turnEndsAt;

    public string Kind => opening.Kind;

    public string StateJson => stateJson;

    public DateTimeOffset ExpiresAt { get; private set; } = time.GetUtcNow() + opening.Lifetime;

    private bool TurnIsRunning => turnId is not null && time.GetUtcNow() < turnEndsAt;

    public DialogTurn Begin(Guid userId, TimeSpan bound)
    {
        if (userId != opening.UserId)
        {
            return new DialogTurn(DialogAccess.NotYours);
        }

        if (TurnIsRunning)
        {
            return new DialogTurn(DialogAccess.Busy);
        }

        turnId = Guid.NewGuid().ToString("N");
        turnEndsAt = time.GetUtcNow() + bound;
        KeepFor(bound > opening.Lifetime ? bound : opening.Lifetime);
        return new DialogTurn(DialogAccess.Granted, turnId, stateJson);
    }

    public DialogView Peek(Guid userId) =>
        userId == opening.UserId ? new DialogView(DialogAccess.Granted, stateJson) : new DialogView(DialogAccess.NotYours);

    public bool Save(string turn, string state)
    {
        if (!TurnIsRunning || !string.Equals(turn, turnId, StringComparison.Ordinal))
        {
            return false;
        }

        stateJson = state;
        turnId = null;
        KeepFor(opening.Lifetime);
        return true;
    }

    public void Release(string turn)
    {
        if (string.Equals(turn, turnId, StringComparison.Ordinal))
        {
            turnId = null;
        }
    }

    private void KeepFor(TimeSpan lifetime) => ExpiresAt = time.GetUtcNow() + lifetime;
}

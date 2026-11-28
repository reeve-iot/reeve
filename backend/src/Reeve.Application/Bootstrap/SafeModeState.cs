namespace Reeve.Application.Bootstrap;

public sealed class SafeModeState : ISafeModeState
{
    public SafeModeState(bool isActive, string? reason, bool autoEngaged = false)
    {
        IsActive = isActive;
        Reason = reason;
        IsAutoEngaged = isActive && autoEngaged;
    }

    public bool IsActive { get; }

    public string? Reason { get; }

    public bool IsAutoEngaged { get; }
}

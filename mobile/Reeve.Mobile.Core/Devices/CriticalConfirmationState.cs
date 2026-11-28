namespace Reeve.Mobile.Core.Devices;

public enum ConfirmationAction
{
    Dispatch,

    ShowConfirm,
}

public sealed class CriticalConfirmationState
{
    public static readonly TimeSpan DefaultConfirmWindow = TimeSpan.FromSeconds(4);

    private readonly TimeSpan _confirmWindow;

    public TimeSpan ConfirmWindow => _confirmWindow;

    private TimeSpan? _armedUntil;

    private string? _armedKey;

    public CriticalConfirmationState(TimeSpan? confirmWindow = null)
    {
        _confirmWindow = confirmWindow ?? DefaultConfirmWindow;
    }

    public ConfirmationAction Press(bool isCritical, string capabilityKey, TimeSpan now)
    {
        if (!isCritical)
        {
            _armedUntil = null;
            _armedKey = null;
            return ConfirmationAction.Dispatch;
        }

        if (IsArmed(now) && string.Equals(_armedKey, capabilityKey, StringComparison.Ordinal))
        {
            _armedUntil = null;
            _armedKey = null;
            return ConfirmationAction.Dispatch;
        }

        _armedUntil = now + _confirmWindow;
        _armedKey = capabilityKey;
        return ConfirmationAction.ShowConfirm;
    }

    public bool IsArmed(TimeSpan now) => _armedUntil is { } until && now <= until;

    public void Reset()
    {
        _armedUntil = null;
        _armedKey = null;
    }
}

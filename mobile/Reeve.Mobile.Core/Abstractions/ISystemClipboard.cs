namespace Reeve.Mobile.Core.Abstractions;

public interface ISystemClipboard
{
    string? CurrentClipLabel { get; }

    void ClearPrimaryClip();
}

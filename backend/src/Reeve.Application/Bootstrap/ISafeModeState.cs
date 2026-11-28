namespace Reeve.Application.Bootstrap;

public interface ISafeModeState
{
    bool IsActive { get; }

    string? Reason { get; }

    bool IsAutoEngaged { get; }
}

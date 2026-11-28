namespace Reeve.Mobile.Core.Abstractions;

public interface IBootstrapPasswordFlowState
{
    bool IsPending { get; }

    string? CurrentPassword { get; }

    void Begin(string currentPassword);

    void Clear();
}

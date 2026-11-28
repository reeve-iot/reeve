using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class BootstrapPasswordFlowState : IBootstrapPasswordFlowState
{
    public bool IsPending { get; private set; }

    public string? CurrentPassword { get; private set; }

    public void Begin(string currentPassword)
    {
        IsPending = true;
        CurrentPassword = currentPassword;
    }

    public void Clear()
    {
        IsPending = false;
        CurrentPassword = null;
    }
}

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeLinkGate
{
    void Bind(Func<CancellationToken, Task> onEnter, Func<CancellationToken, Task> onExit);

    bool IsOwner { get; }

    void EnsureOwner();
}

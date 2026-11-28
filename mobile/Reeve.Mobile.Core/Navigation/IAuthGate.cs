namespace Reeve.Mobile.Core.Navigation;

public interface IAuthGate
{
    Task<bool> AwaitAuthResolvedAsync();

    bool IsAuthenticated { get; }
}

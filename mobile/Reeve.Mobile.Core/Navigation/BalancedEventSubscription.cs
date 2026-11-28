namespace Reeve.Mobile.Core.Navigation;

public sealed class BalancedEventSubscription
{
    private readonly Action subscribe;
    private readonly Action unsubscribe;
    private bool attached;

    public BalancedEventSubscription(Action subscribe, Action unsubscribe)
    {
        this.subscribe = subscribe ?? throw new ArgumentNullException(nameof(subscribe));
        this.unsubscribe = unsubscribe ?? throw new ArgumentNullException(nameof(unsubscribe));
    }

    public bool IsAttached => attached;

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        attached = true;
        subscribe();
    }

    public void Detach()
    {
        if (!attached)
        {
            return;
        }

        attached = false;
        unsubscribe();
    }
}

namespace Reeve.Mobile.Core.Navigation;

public static class SessionReconciliation
{
    public static bool ShouldReapply(
        bool initialized,
        bool isInitializing,
        bool? lastAppliedAuthenticated,
        bool currentAuthenticated)
    {
        if (!initialized || isInitializing || lastAppliedAuthenticated is null)
        {
            return false;
        }

        return lastAppliedAuthenticated.Value != currentAuthenticated;
    }

    public static bool ShouldApplyOnSessionChanged(
        bool isInitializing,
        bool? lastAppliedAuthenticated,
        bool currentAuthenticated)
    {
        if (isInitializing)
        {
            return false;
        }

        return lastAppliedAuthenticated != currentAuthenticated;
    }
}

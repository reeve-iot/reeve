using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class SessionReconciliationTests
{
    [Theory]
    [InlineData(true, false, true, false, true, "a 401 tore the session down while a modal detached the subscriber: ShowLoginState must finally run")]
    [InlineData(true, false, false, true, true, "a login happened while the subscriber was detached: reveal the tabs")]
    [InlineData(true, false, true, true, false, "an ordinary modal dismissal must not reset the user to the Home tab")]
    [InlineData(true, false, false, false, false, "an ordinary modal dismissal on the login screen must not re-apply")]
    [InlineData(false, false, null, true, false, "before cold start has run, InitializeSessionOnceAsync applies the first state itself")]
    [InlineData(true, true, true, false, false, "the initial resolution owns applying state; reconcile must not interleave a second ApplyState")]
    [InlineData(true, false, null, false, false, "nothing applied yet means nothing to compare against")]
    public void ShouldReapply_follows_drift_between_the_applied_and_the_live_session(
        bool initialized,
        bool isInitializing,
        bool? lastApplied,
        bool current,
        bool expected,
        string scenario)
    {
        var reapply = SessionReconciliation.ShouldReapply(
            initialized: initialized,
            isInitializing: isInitializing,
            lastAppliedAuthenticated: lastApplied,
            currentAuthenticated: current);

        Assert.True(expected == reapply, scenario);
    }

    [Theory]
    [InlineData(false, false, false, false, "a changed base URL raised while signed out re-asserts the applied state: nothing to re-apply")]
    [InlineData(false, true, true, false, "a raise while still signed in must not yank the user off their tab")]
    [InlineData(false, true, false, true, "the cure that must NOT be undone: a session that ended still routes to ShowLoginState")]
    [InlineData(false, false, true, true, "a sign-in completed while the login screen showed: reveal the tabs")]
    [InlineData(false, null, true, true, "nothing on screen yet, and this raise may be the only one that arrives (signed in)")]
    [InlineData(false, null, false, true, "nothing on screen yet, and this raise may be the only one that arrives (signed out)")]
    [InlineData(true, null, true, false, "the cold-start resolution owns the first state; a racing raise stands down")]
    [InlineData(true, true, false, false, "cold start still resolving: stand down even on genuine drift (sign-out)")]
    [InlineData(true, false, true, false, "cold start still resolving: stand down even on genuine drift (sign-in)")]
    public void ShouldApplyOnSessionChanged_applies_only_on_drift_or_when_nothing_is_applied_yet(
        bool isInitializing,
        bool? lastApplied,
        bool current,
        bool expected,
        string scenario)
    {
        var apply = SessionReconciliation.ShouldApplyOnSessionChanged(
            isInitializing: isInitializing,
            lastAppliedAuthenticated: lastApplied,
            currentAuthenticated: current);

        Assert.True(expected == apply, scenario);
    }
}

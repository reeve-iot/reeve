using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class AuthGatedNavigationTests
{
    [Fact]
    public async Task NavigateAsync_UnauthenticatedResolvedGate_RoutesToLoginAndNeverPushes()
    {
        var gate = new FakeAuthGate(authenticated: false);
        var pushed = 0;
        var redirected = 0;

        await AuthGatedNavigation.NavigateAsync(
            gate,
            pushAsync: () => { pushed++; return Task.CompletedTask; },
            redirectToLoginAsync: () => { redirected++; return Task.CompletedTask; });

        Assert.Equal(0, pushed);
        Assert.Equal(1, redirected);
    }

    [Fact]
    public async Task NavigateAsync_AuthenticatedResolvedGate_PushesAndNeverRedirects()
    {
        var gate = new FakeAuthGate(authenticated: true);
        var pushed = 0;
        var redirected = 0;

        await AuthGatedNavigation.NavigateAsync(
            gate,
            pushAsync: () => { pushed++; return Task.CompletedTask; },
            redirectToLoginAsync: () => { redirected++; return Task.CompletedTask; });

        Assert.Equal(1, pushed);
        Assert.Equal(0, redirected);
    }

    [Fact]
    public async Task NavigateAsync_NullGate_RoutesToLoginAndNeverPushes()
    {
        var pushed = 0;
        var redirected = 0;

        await AuthGatedNavigation.NavigateAsync(
            gate: null,
            pushAsync: () => { pushed++; return Task.CompletedTask; },
            redirectToLoginAsync: () => { redirected++; return Task.CompletedTask; });

        Assert.Equal(0, pushed);
        Assert.Equal(1, redirected);
    }

    [Fact]
    public async Task NavigateAsync_ReadsAuthenticatedOnlyAfterGateResolves()
    {
        var gate = new FakeAuthGate(authenticated: true);

        await AuthGatedNavigation.NavigateAsync(
            gate,
            pushAsync: () => Task.CompletedTask,
            redirectToLoginAsync: () => Task.CompletedTask);

        Assert.True(gate.GateWasAwaited);
        Assert.False(gate.AuthReadBeforeGateResolved);
    }

    [Fact]
    public async Task NavigateAsync_GateClosedWithItsPage_NeitherPushesNorRedirects()
    {
        var gate = new FakeAuthGate(authenticated: true) { Open = false };
        var pushed = 0;
        var redirected = 0;

        await AuthGatedNavigation.NavigateAsync(
            gate,
            pushAsync: () => { pushed++; return Task.CompletedTask; },
            redirectToLoginAsync: () => { redirected++; return Task.CompletedTask; });

        Assert.Equal(0, pushed);
        Assert.Equal(0, redirected);
    }

    private sealed class FakeAuthGate : IAuthGate
    {
        private readonly bool authenticated;
        private bool resolved;

        public FakeAuthGate(bool authenticated) => this.authenticated = authenticated;

        public bool GateWasAwaited { get; private set; }

        public bool AuthReadBeforeGateResolved { get; private set; }

        public bool Open { get; init; } = true;

        public async Task<bool> AwaitAuthResolvedAsync()
        {
            GateWasAwaited = true;
            await Task.Yield();
            resolved = true;
            return Open;
        }

        public bool IsAuthenticated
        {
            get
            {
                if (!resolved)
                {
                    AuthReadBeforeGateResolved = true;
                }

                return authenticated;
            }
        }
    }
}

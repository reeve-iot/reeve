using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class AuthGateResolverTests
{
    [Fact]
    public async Task ResolveAndReleaseAsync_WhenApplyStateThrows_StillReleasesGate()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? captured = null;

        await AuthGateResolver.ResolveAndReleaseAsync(
            applyState: () => throw new InvalidOperationException("ShowLoginState blew up"),
            releaseGate: () => gate.TrySetResult(),
            onError: ex => captured = ex);

        Assert.True(gate.Task.IsCompletedSuccessfully);
        Assert.IsType<InvalidOperationException>(captured);
    }

    [Fact]
    public async Task ResolveAndReleaseAsync_WhenApplyStateThrows_DoesNotPropagate()
    {
        var released = false;

        var act = () => AuthGateResolver.ResolveAndReleaseAsync(
            applyState: () => Task.FromException(new InvalidOperationException("boom")),
            releaseGate: () => released = true);

        await act();
        Assert.True(released);
    }

    [Fact]
    public async Task ResolveAndReleaseAsync_WhenApplyStateSucceeds_AppliesThenReleasesOnce()
    {
        var order = new List<string>();

        await AuthGateResolver.ResolveAndReleaseAsync(
            applyState: () => { order.Add("apply"); return Task.CompletedTask; },
            releaseGate: () => order.Add("release"));

        Assert.Equal(new[] { "apply", "release" }, order);
    }

    [Fact]
    public async Task ResolveAndReleaseAsync_RuntimeTransition_WhenApplyStateThrowsWithAlreadyReleasedGate_SwallowsAndDoesNotFault()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult();
        Exception? captured = null;

        await AuthGateResolver.ResolveAndReleaseAsync(
            applyState: () => throw new InvalidOperationException("ShowLoginState blew up on logout"),
            releaseGate: () => gate.TrySetResult(),
            onError: ex => captured = ex);

        Assert.IsType<InvalidOperationException>(captured);
        Assert.True(gate.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ResolveAndReleaseAsync_WithNullArguments_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => AuthGateResolver.ResolveAndReleaseAsync(null!, () => { }));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => AuthGateResolver.ResolveAndReleaseAsync(() => Task.CompletedTask, null!));
    }
}

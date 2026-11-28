using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class BalancedEventSubscriptionTests
{
    [Fact]
    public void ReCreatedHost_DetachesBeforeNextAttaches_LeavesExactlyOneHandler()
    {
        var source = new FakeEventSource();

        var first = SubscriptionFor(source, "host-1");
        first.Attach();
        Assert.Equal(1, source.HandlerCount);
        first.Detach();
        Assert.Equal(0, source.HandlerCount);

        var second = SubscriptionFor(source, "host-2");
        second.Attach();

        Assert.Equal(1, source.HandlerCount);
        source.Raise();
        Assert.Equal(new[] { "host-2" }, source.Fired);
    }

    [Fact]
    public void WithoutDetach_SourceRetainsBothHandlers()
    {
        var source = new FakeEventSource();

        SubscriptionFor(source, "host-1").Attach();
        SubscriptionFor(source, "host-2").Attach();

        Assert.Equal(2, source.HandlerCount);
    }

    [Fact]
    public void Attach_CalledTwice_SubscribesOnlyOnce()
    {
        var source = new FakeEventSource();
        var sub = SubscriptionFor(source, "host");

        sub.Attach();
        sub.Attach();

        Assert.True(sub.IsAttached);
        Assert.Equal(1, source.HandlerCount);
    }

    [Fact]
    public void Detach_WhenNotAttached_IsNoOp()
    {
        var source = new FakeEventSource();
        var sub = SubscriptionFor(source, "host");

        sub.Detach();

        Assert.False(sub.IsAttached);
        Assert.Equal(0, source.HandlerCount);
    }

    [Fact]
    public void ReAttach_AfterDetach_ResubscribesLiveHost()
    {
        var source = new FakeEventSource();
        var sub = SubscriptionFor(source, "host");

        sub.Attach();
        sub.Detach();
        sub.Attach();

        Assert.Equal(1, source.HandlerCount);
        source.Raise();
        Assert.Equal(new[] { "host" }, source.Fired);
    }

    private static BalancedEventSubscription SubscriptionFor(FakeEventSource source, string tag)
    {
        void Handler(object? sender, EventArgs e) => source.Fired.Add(tag);
        return new BalancedEventSubscription(
            () => source.Changed += Handler,
            () => source.Changed -= Handler);
    }

    private sealed class FakeEventSource
    {
        public event EventHandler? Changed;

        public List<string> Fired { get; } = new();

        public int HandlerCount => Changed?.GetInvocationList().Length ?? 0;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }
}

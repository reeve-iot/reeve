using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PeerInvokeDispatcherTests
{
    private sealed class FuncPeer(Func<PeerCallContext, string, Task<string>> fn) : IOutputPlugin, IPeerCallHandler
    {
        public Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct) => fn(caller, payload);
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static (Guid Id, string Type, IPeerCallHandler Handler) Peer(
        string type, Func<string, string> reply, Guid? id = null) =>
        (id ?? Guid.NewGuid(), type, new FuncPeer((_, payload) => Task.FromResult(reply(payload))));

    private static (PluginPeerInvokeAccess Sut, IPluginInstanceManager Mgr, IPluginAuditSink Audit, Guid Caller) Build(
        params (Guid Id, string Type, IPeerCallHandler Handler)[] roster)
    {
        var caller = Guid.NewGuid();
        var mgr = Substitute.For<IPluginInstanceManager>();
        mgr.GetPeerCallableInstances().Returns(roster);
        mgr.GetPluginTypeId(caller).Returns("consumer");
        var audit = Substitute.For<IPluginAuditSink>();
        return (new PluginPeerInvokeAccess(caller, mgr, audit), mgr, audit, caller);
    }

    [Fact]
    public async Task single_instance_is_invoked_and_reply_returned()
    {
        var (sut, _, _, _) = Build(Peer("spotify", p => $"echo:{p}"));
        (await sut.InvokeAsync("spotify", "hi")).Should().Be("echo:hi");
    }

    [Fact]
    public async Task handler_receives_full_caller_identity()
    {
        PeerCallContext? captured = null;
        var peer = (Guid.NewGuid(), "spotify", (IPeerCallHandler)new FuncPeer((c, _) =>
        {
            captured = c;
            return Task.FromResult("ok");
        }));
        var (sut, _, _, caller) = Build(peer);

        await sut.InvokeAsync("spotify", "{}");

        captured!.CallerPluginTypeId.Should().Be("consumer");
        captured.CallerInstanceId.Should().Be(caller);
    }

    [Fact]
    public async Task type_match_is_case_insensitive()
    {
        var (sut, _, _, _) = Build(Peer("spotify", _ => "ok"));
        (await sut.InvokeAsync("SPOTIFY", "x")).Should().Be("ok");
    }

    [Fact]
    public async Task no_instance_throws_NotAvailable()
    {
        var (sut, _, _, _) = Build();
        await Assert.ThrowsAsync<PeerPluginNotAvailableException>(() => sut.InvokeAsync("spotify", "x"));
    }

    [Fact]
    public async Task wrong_type_throws_NotAvailable()
    {
        var (sut, _, _, _) = Build(Peer("hue", _ => "x"));
        await Assert.ThrowsAsync<PeerPluginNotAvailableException>(() => sut.InvokeAsync("spotify", "x"));
    }

    [Fact]
    public async Task two_instances_without_id_throws_Ambiguous()
    {
        var (sut, _, _, _) = Build(Peer("spotify", _ => "a"), Peer("spotify", _ => "b"));
        var ex = await Assert.ThrowsAsync<PeerPluginAmbiguousException>(() => sut.InvokeAsync("spotify", "x"));
        ex.MatchCount.Should().Be(2);
    }

    [Fact]
    public async Task two_instances_with_id_resolves_one()
    {
        var id = Guid.NewGuid();
        var (sut, _, _, _) = Build(Peer("spotify", _ => "chosen", id), Peer("spotify", _ => "other"));
        (await sut.InvokeAsync("spotify", "x", id)).Should().Be("chosen");
    }

    [Fact]
    public async Task unknown_id_for_existing_type_throws_NotAvailable()
    {
        var (sut, _, _, _) = Build(Peer("spotify", _ => "a"));
        await Assert.ThrowsAsync<PeerPluginNotAvailableException>(() => sut.InvokeAsync("spotify", "x", Guid.NewGuid()));
    }

    [Fact]
    public async Task self_invoke_is_excluded()
    {
        var caller = Guid.NewGuid();
        var mgr = Substitute.For<IPluginInstanceManager>();
        mgr.GetPeerCallableInstances().Returns(new[] { (caller, "self", (IPeerCallHandler)new FuncPeer((_, _) => Task.FromResult("x"))) });
        mgr.GetPluginTypeId(caller).Returns("self");
        var sut = new PluginPeerInvokeAccess(caller, mgr, Substitute.For<IPluginAuditSink>());
        await Assert.ThrowsAsync<PeerPluginNotAvailableException>(() => sut.InvokeAsync("self", "x"));
        sut.GetPeers().Should().BeEmpty();
    }

    [Fact]
    public async Task producer_exception_is_masked()
    {
        var peer = (Guid.NewGuid(), "spotify", (IPeerCallHandler)new FuncPeer((_, _) =>
            throw new InvalidOperationException("SECRET internal detail")));
        var (sut, _, _, _) = Build(peer);
        var ex = await Assert.ThrowsAsync<PeerInvokeException>(() => sut.InvokeAsync("spotify", "x"));
        ex.Message.Should().NotContain("SECRET");
    }

    [Fact]
    public void GetPeers_is_own_exclusive_and_reports_type()
    {
        var caller = Guid.NewGuid();
        var other = Guid.NewGuid();
        var mgr = Substitute.For<IPluginInstanceManager>();
        mgr.GetPeerCallableInstances().Returns(new[]
        {
            (caller, "me", (IPeerCallHandler)new FuncPeer((_, _) => Task.FromResult("x"))),
            (other, "spotify", (IPeerCallHandler)new FuncPeer((_, _) => Task.FromResult("y"))),
        });
        var sut = new PluginPeerInvokeAccess(caller, mgr, Substitute.For<IPluginAuditSink>());
        sut.GetPeers().Should().ContainSingle().Which.Should().BeEquivalentTo(new PeerPluginRef(other, "spotify"));
    }

    [Fact]
    public async Task recursion_depth_is_guarded()
    {
        PluginPeerInvokeAccess? facade = null;
        var echo = new FuncPeer((_, _) => facade!.InvokeAsync("echo", "x"));
        var id = Guid.NewGuid();
        var mgr = Substitute.For<IPluginInstanceManager>();
        mgr.GetPeerCallableInstances().Returns(new[] { (id, "echo", (IPeerCallHandler)echo) });
        mgr.GetPluginTypeId(Arg.Any<Guid>()).Returns("consumer");
        facade = new PluginPeerInvokeAccess(Guid.NewGuid(), mgr, Substitute.For<IPluginAuditSink>());

        var ex = await Assert.ThrowsAsync<PeerInvokeException>(() => facade.InvokeAsync("echo", "x"));
        ex.Message.Should().Contain("depth");
    }

    [Fact]
    public async Task The_depth_entered_by_a_pool_endpoint_counts_toward_the_limit()
    {
        var invoked = false;
        var (sut, _, audit, _) = Build(Peer("spotify", payload =>
        {
            invoked = true;
            return payload;
        }));

        using (PeerCallDepth.Enter(PeerCallDepth.Max))
        {
            var ex = await Assert.ThrowsAsync<PeerInvokeException>(() => sut.InvokeAsync("spotify", "x"));
            ex.Message.Should().Contain($"({PeerCallDepth.Max})");
        }

        invoked.Should().BeFalse();
        await audit.Received(1).WriteAsync(
            "peer-invoke", "plugin", Arg.Any<Guid?>(), Arg.Any<Guid?>(),
            Arg.Is<object?>(metadata => Outcome(metadata) == "depth-exceeded"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task successful_call_is_not_audited()
    {
        var targetId = Guid.NewGuid();
        var (sut, _, audit, _) = Build(Peer("spotify", _ => "ok", targetId));

        var reply = await sut.InvokeAsync("spotify", "x");

        reply.Should().Be("ok");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task unavailable_peer_is_still_audited()
    {
        var (sut, _, audit, _) = Build();
        await Assert.ThrowsAsync<PeerPluginNotAvailableException>(() => sut.InvokeAsync("spotify", "x"));
        await audit.Received(1).WriteAsync(
            "peer-invoke", "plugin", Arg.Any<Guid?>(), Arg.Any<Guid?>(), Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task masked_failure_is_audited()
    {
        var peer = (Guid.NewGuid(), "spotify", (IPeerCallHandler)new FuncPeer((_, _) => throw new InvalidOperationException("boom")));
        var (sut, _, audit, _) = Build(peer);
        await Assert.ThrowsAsync<PeerInvokeException>(() => sut.InvokeAsync("spotify", "x"));
        await audit.Received(1).WriteAsync(
            "peer-invoke", "plugin", Arg.Any<Guid?>(), Arg.Any<Guid?>(), Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_cancelled_peer_call_is_still_audited()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var targetId = Guid.NewGuid();
        var peer = (targetId, "spotify", (IPeerCallHandler)new FuncPeer((_, _) =>
        {
            caller.Token.ThrowIfCancellationRequested();
            return Task.FromResult("never");
        }));
        var (sut, _, audit, _) = Build(peer);

        await Assert.ThrowsAsync<OperationCanceledException>(() => sut.InvokeAsync("spotify", "x", ct: caller.Token));

        await audit.Received(1).WriteAsync(
            "peer-invoke", "plugin", targetId, Arg.Any<Guid?>(),
            Arg.Is<object?>(metadata => Outcome(metadata) == "cancelled"), Arg.Any<CancellationToken>());
    }

    private static string Outcome(object? metadata) =>
        metadata?.GetType().GetProperty("outcome")?.GetValue(metadata) as string ?? "";
}

using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.Tests.Cluster.Ask;

public sealed class ReeveMemberAskDispatcherTests : IDisposable
{
    private const string Kind = "test.echo";

    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly ReplicaProcessIdentity identity;
    private readonly ReplicaRelayEnvelope envelope;
    private readonly ReeveMemberAskDispatcher dispatcher;

    public ReeveMemberAskDispatcherTests()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("a");
        identity = new ReplicaProcessIdentity(replica);
        envelope = new ReplicaRelayEnvelope(keys);
        dispatcher = new ReeveMemberAskDispatcher(
            identity, envelope, Options.Create(new HostOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(800) }),
            NullLogger<ReeveMemberAskDispatcher>.Instance);
    }

    public void Dispose() => dispatcher.Dispose();

    [Fact]
    public async Task A_request_for_this_process_runs_its_handler_and_answers_ok_with_the_body()
    {
        using var _ = dispatcher.Handle(Kind, (body, _) => Task.FromResult("echo:" + body));

        var answer = await AskAsync(Request(Kind, identity.Local.ProcessId, "hello"));

        answer.Status.Should().Be(ReplicaRelayStatus.Ok);
        answer.Body.Should().Be("echo:hello");
    }

    [Fact]
    public async Task A_request_addressed_to_the_replica_runs_without_a_process_check()
    {
        using var _ = dispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        (await AskAsync(Request(Kind, null, "x"))).Status.Should().Be(ReplicaRelayStatus.Ok);
    }

    [Fact]
    public async Task A_request_for_another_process_of_this_replica_answers_gone_without_running()
    {
        var ran = false;
        using var _ = dispatcher.Handle(Kind, (body, _) => { ran = true; return Task.FromResult(body); });

        var answer = await AskAsync(Request(Kind, Guid.NewGuid(), "x"));

        answer.Status.Should().Be(ReplicaRelayStatus.Gone);
        ran.Should().BeFalse();
    }

    [Fact]
    public async Task The_process_check_comes_before_stopping_and_an_unknown_type()
    {
        await dispatcher.StoppingAsync(CancellationToken.None);

        (await AskAsync(Request("never.registered", Guid.NewGuid(), "x"))).Status.Should().Be(ReplicaRelayStatus.Gone);
    }

    [Fact]
    public async Task A_stopping_process_answers_busy_without_running_the_handler()
    {
        var ran = false;
        using var _ = dispatcher.Handle(Kind, (body, _) => { ran = true; return Task.FromResult(body); });
        await dispatcher.StoppingAsync(CancellationToken.None);

        dispatcher.IsStopping.Should().BeTrue();
        (await AskAsync(Request(Kind, identity.Local.ProcessId, "x"))).Status.Should().Be(ReplicaRelayStatus.Busy);
        ran.Should().BeFalse();
    }

    [Fact]
    public async Task A_type_with_no_handler_yet_answers_busy() =>
        (await AskAsync(Request("not.yet", identity.Local.ProcessId, "x"))).Status.Should().Be(ReplicaRelayStatus.Busy);

    [Fact]
    public async Task A_disposed_registration_stops_serving_its_type()
    {
        dispatcher.Handle(Kind, (body, _) => Task.FromResult(body)).Dispose();

        (await AskAsync(Request(Kind, identity.Local.ProcessId, "x"))).Status.Should().Be(ReplicaRelayStatus.Busy);
    }

    [Fact]
    public void A_second_handler_for_a_type_is_refused()
    {
        using var _ = dispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        var second = () => dispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        second.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task A_handler_that_throws_answers_failed_without_its_message()
    {
        using var _ = dispatcher.Handle(Kind, (_, _) => throw new InvalidOperationException("secret-detail"));

        var bytes = await dispatcher.HandleAsync(new AskRequest(null, null, Request(Kind, identity.Local.ProcessId, "x")), CancellationToken.None);
        var answer = envelope.OpenAnswer(bytes, LastRequestId)!;

        answer.Status.Should().Be(ReplicaRelayStatus.Failed);
        answer.Body.Should().BeNull();
    }

    [Fact]
    public async Task An_answer_that_cannot_be_sealed_returns_empty_and_the_caller_reads_it_as_failed()
    {
        var sealing = new ReplicaRelayEnvelope(new AnswerSealFailsProvider(keys));
        using var failing = new ReeveMemberAskDispatcher(
            identity, sealing, Options.Create(new HostOptions()), NullLogger<ReeveMemberAskDispatcher>.Instance);
        using var _ = failing.Handle(Kind, (body, _) => Task.FromResult(body));
        var request = Request(Kind, identity.Local.ProcessId, "x");

        var bytes = await failing.HandleAsync(new AskRequest(null, null, request), CancellationToken.None);

        bytes.IsEmpty.Should().BeTrue();
        envelope.OpenAnswer(bytes, LastRequestId).Should().BeNull();
    }

    [Fact]
    public async Task A_handler_cancelled_by_the_library_answers_failed()
    {
        using var _ = dispatcher.Handle(Kind, async (body, ct) => { await Task.Delay(Timeout.Infinite, ct); return body; });
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        (await AskAsync(Request(Kind, identity.Local.ProcessId, "x"), cancelled.Token)).Status.Should().Be(ReplicaRelayStatus.Failed);
    }

    [Fact]
    public async Task A_request_that_does_not_open_answers_failed()
    {
        var foreign = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider()).SealRequest(
            new ReplicaRelayRequest(Guid.NewGuid(), Kind, null, "x"));
        using var _ = dispatcher.Handle(Kind, (body, _) => Task.FromResult(body));

        foreach (var payload in new ReadOnlyMemory<byte>[] { foreign, new byte[] { 1, 2, 3 }, ReadOnlyMemory<byte>.Empty })
        {
            var bytes = await dispatcher.HandleAsync(new AskRequest(null, null, payload), CancellationToken.None);
            envelope.OpenAnswer(bytes, Guid.Empty)!.Status.Should().Be(ReplicaRelayStatus.Failed);
        }
    }

    [Fact]
    public async Task A_stop_waits_for_a_taken_request_and_cancels_one_that_outruns_the_drain()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = dispatcher.Handle(Kind, async (body, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return body;
        });
        var answer = AskAsync(Request(Kind, identity.Local.ProcessId, "x"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await dispatcher.StoppingAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        (await answer.WaitAsync(TimeSpan.FromSeconds(10))).Status.Should().Be(ReplicaRelayStatus.Failed);
    }

    private Guid LastRequestId { get; set; }

    private ReadOnlyMemory<byte> Request(string type, Guid? expectedProcess, string body)
    {
        LastRequestId = Guid.NewGuid();
        return envelope.SealRequest(new ReplicaRelayRequest(LastRequestId, type, expectedProcess, body));
    }

    private async Task<ReplicaRelayAnswer> AskAsync(ReadOnlyMemory<byte> request, CancellationToken cancellationToken = default)
    {
        var requestId = LastRequestId;
        var bytes = await dispatcher.HandleAsync(new AskRequest(null, null, request), cancellationToken);
        return envelope.OpenAnswer(bytes, requestId) ?? throw new InvalidOperationException("The answer did not open.");
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadCommandResponseSinkAwaiterTests
{
    private static readonly Guid InstanceA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly IWorkloadCommandResponseHandler NoopResponseHandler = new NoopHandler();

    private sealed class NoopHandler : IWorkloadCommandResponseHandler
    {
        public Task CompleteCommandFromResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private static WorkloadCommandResponseSink Build(
        IWorkloadCommandAwaiter awaiter,
        IWorkloadCommandResponseHandler handler,
        IWorkloadSessionSink inner) =>
        new(inner, handler, awaiter, NullLogger<WorkloadCommandResponseSink>.Instance);

    [Fact]
    public async Task Local_waiter_completes_even_when_the_durable_test_double_does_nothing()
    {
        var awaiter = new InProcessWorkloadCommandAwaiter();
        var inner = Substitute.For<IWorkloadSessionSink>();
        var sink = Build(awaiter, NoopResponseHandler, inner);

        var correlation = Guid.NewGuid();
        using var waiter = awaiter.RegisterWaiter(InstanceA, correlation);
        var response = new AdapterCommandResponse(correlation, Success: true, PayloadJson: "{\"ok\":true}");

        await sink.OnCommandResponseAsync(InstanceA, response);

        waiter.Completion.IsCompletedSuccessfully.Should().BeTrue();
        (await waiter.Completion).Should().BeSameAs(response);
    }

    [Fact]
    public async Task Response_flows_to_both_the_durable_handler_and_inner_ingestion()
    {
        var awaiter = new InProcessWorkloadCommandAwaiter();
        var handler = Substitute.For<IWorkloadCommandResponseHandler>();
        handler.CompleteCommandFromResponseAsync(Arg.Any<Guid>(), Arg.Any<AdapterCommandResponse>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var inner = Substitute.For<IWorkloadSessionSink>();
        var sink = Build(awaiter, handler, inner);

        var correlation = Guid.NewGuid();
        using var waiter = awaiter.RegisterWaiter(InstanceA, correlation);
        var response = new AdapterCommandResponse(correlation, Success: true);

        await sink.OnCommandResponseAsync(InstanceA, response);

        waiter.Completion.IsCompletedSuccessfully.Should().BeTrue();
        await handler.Received(1).CompleteCommandFromResponseAsync(InstanceA, response, Arg.Any<CancellationToken>());
        await inner.Received(1).OnCommandResponseAsync(InstanceA, response, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_faulting_durable_handler_does_not_stop_the_in_process_waiter_or_ingestion()
    {
        var awaiter = new InProcessWorkloadCommandAwaiter();
        var handler = Substitute.For<IWorkloadCommandResponseHandler>();
        handler.CompleteCommandFromResponseAsync(Arg.Any<Guid>(), Arg.Any<AdapterCommandResponse>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("redis down"));
        var inner = Substitute.For<IWorkloadSessionSink>();
        var sink = Build(awaiter, handler, inner);

        var correlation = Guid.NewGuid();
        using var waiter = awaiter.RegisterWaiter(InstanceA, correlation);
        var response = new AdapterCommandResponse(correlation, Success: true);

        await sink.OnCommandResponseAsync(InstanceA, response);

        waiter.Completion.IsCompletedSuccessfully.Should().BeTrue();
        await inner.Received(1).OnCommandResponseAsync(InstanceA, response, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_response_with_no_registered_waiter_is_a_harmless_noop()
    {
        var awaiter = new InProcessWorkloadCommandAwaiter();
        var inner = Substitute.For<IWorkloadSessionSink>();
        var sink = Build(awaiter, NoopResponseHandler, inner);

        await sink.OnCommandResponseAsync(InstanceA, new AdapterCommandResponse(Guid.NewGuid(), Success: false));

        awaiter.PendingCount.Should().Be(0);
        await inner.Received(1).OnCommandResponseAsync(InstanceA, Arg.Any<AdapterCommandResponse>(), Arg.Any<CancellationToken>());
    }
}

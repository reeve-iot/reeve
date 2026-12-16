using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class BlockRevealForwardTests : IAsyncLifetime
{
    private const string Pool = "garage";

    private static readonly Guid Subject = PluginExtensionGrantScope.DeriveInstanceId(ScopeRig.TypeId);

    private static readonly TimeSpan HangGuard = PooledBlockRig.HangGuard;

    private readonly IReplicaRequestRelay hostRelay = Substitute.For<IReplicaRequestRelay>();
    private readonly IReplicaRequestRelay forwarderRelay = Substitute.For<IReplicaRequestRelay>();
    private readonly KnownSecretRegistry hostSecrets = new();
    private readonly RecordingPoolTypeForward loopback = new();
    private PooledBlockRig host = null!;
    private PooledBlockRig forwarder = null!;
    private PoolCallbackSessions sessions = null!;
    private int callbackSends;
    private bool dropCallbacks;

    public async ValueTask InitializeAsync()
    {
        forwarderRelay.Local.Returns(new ReplicaProcess("forwarder", Guid.NewGuid()));
        forwarderRelay.AnswerSize(Arg.Any<string>()).Returns(call => call.ArgAt<string>(0).Length);
        hostRelay.Local.Returns(new ReplicaProcess("host", Guid.NewGuid()));
        hostRelay.SendOverhead.Returns(TimeSpan.FromSeconds(4));
        hostRelay.MaxPayloadBytes.Returns(1024 * 1024);
        hostRelay.RequestSize(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(call => call.ArgAt<string>(1).Length);
        sessions = BlockForwardingDoubles.Sessions(forwarderRelay);
        hostRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                callbackSends++;
                return dropCallbacks
                    ? new ReplicaRelayOutcome.NoAnswer()
                    : (ReplicaRelayOutcome)new ReplicaRelayOutcome.Answered(await sessions.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(5)));
            });
        host = await PooledBlockRig.StartAsync();
        var operation = new ForwardedBlockExecution(host.ScopeFactory, typeId => typeId == ScopeRig.TypeId ? host.Owner : null, hostRelay, NullLoggerFactory.Instance, hostSecrets);
        loopback.Answer = (destination, name, body, callId, run, token) => operation.RunAsync(
            new PoolTypeForwardRequest(
                Reeve.PluginHost.Protocol.PoolBuild.Current, destination.PoolId, destination.PoolReplicaId, destination.PluginTypeId, name, body, 300_000,
                forwarderRelay.Local, callId!.Value, run),
            token);
        forwarder = await PooledBlockRig.StartAsync(
            forwarding: BlockForwardingDoubles.Over(new FixedHeldPool(Pool), BlockForwardingDoubles.HostedBy(Pool), loopback, sessions));
    }

    public async ValueTask DisposeAsync()
    {
        await host.DisposeAsync();
        await forwarder.DisposeAsync();
    }

    private static BlockTypeDescriptor SecretBlock() =>
        PooledBlockRig.Block(
            inputs: [PooledBlockRig.Port("Headers", "Map<String,String>", sensitive: true), PooledBlockRig.Port("Text", "String")],
            outputs: [PooledBlockRig.Port("Result", "String")]);

    private static IReadOnlyDictionary<string, object?> Held() =>
        PooledWorkflowBlockPluginTests.Inputs(("Headers", new Dictionary<string, string> { ["Authorization"] = "stored" }), ("Text", "t"));

    private sealed class Library : IWorkflowBlockSecrets
    {
        public Exception? Refuse { get; set; }

        public List<(string Input, string Value)> Asked { get; } = [];

        public ValueTask<IReadOnlyDictionary<string, string>> RevealAsync(
            string input, IReadOnlyDictionary<string, string> value, CancellationToken cancellationToken)
        {
            if (Refuse is not null)
            {
                throw Refuse;
            }

            Asked.Add((input, value["Authorization"]));
            return ValueTask.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["Authorization"] = "revealed" });
        }
    }

    private sealed class Refused(string code) : Exception("The secret cannot be resolved."), IWorkflowCodedException
    {
        public string Code => code;
    }

    private async Task<JsonElement> HostRevealAsync(Guid handle, string input = "Headers") =>
        await host.Scopes.HostCallAsync(
            BlockHostTargets.RevealSecret,
            new BlockSecretRevealRequest(Subject, handle, input),
            PoolPluginJson.Default.BlockSecretRevealRequest,
            host.Scopes.Opened.Last().BindingId);

    private Task RunAsync(Library library)
    {
        var factory = forwarder.Factory(SecretBlock());
        return RunAsync(factory, library);
    }

    private async Task RunAsync(PooledWorkflowBlockFactory factory, Library library)
    {
        await using var run = forwarder.NewRun();
        await PooledWorkflowBlockPluginTests.ExecuteAsync(forwarder, factory, run, Held(), secrets: library);
    }

    [Fact]
    public async Task A_reveal_of_a_forwarded_execute_is_answered_with_the_plaintext_the_backend_that_runs_the_workflow_made()
    {
        var library = new Library();
        JsonElement answer = default;
        host.Scopes.OnExecute = async (request, _, _) =>
        {
            answer = await HostRevealAsync(request.RevealHandle!.Value);
            return PooledWorkflowBlockPluginTests.Outputs();
        };

        await RunAsync(library).WaitAsync(HangGuard);

        answer.GetProperty("values").GetProperty("Authorization").GetString().Should().Be("revealed");
        library.Asked.Should().ContainSingle().Which.Should().Be(("Headers", "stored"));
        forwarder.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_value_revealed_for_a_forwarded_execute_is_masked_in_what_the_host_of_the_pool_logs()
    {
        var library = new Library();
        string? logged = null;
        host.Scopes.OnExecute = async (request, _, _) =>
        {
            var revealed = await HostRevealAsync(request.RevealHandle!.Value);
            var value = revealed.GetProperty("values").GetProperty("Authorization").GetString()!;
            logged = hostSecrets.Mask($"the plugin sent {value} and also other-text");
            return PooledWorkflowBlockPluginTests.Outputs();
        };

        await RunAsync(library).WaitAsync(HangGuard);

        logged.Should().Be("the plugin sent *** and also other-text");
    }

    [Fact]
    public async Task A_coded_fault_of_the_library_reaches_the_pool_with_its_workflow_code_and_the_next_reveal_of_the_execute_works()
    {
        var library = new Library { Refuse = new Refused("secret-unresolved") };
        PoolCallException? fault = null;
        JsonElement second = default;
        host.Scopes.OnExecute = async (request, _, _) =>
        {
            try
            {
                await HostRevealAsync(request.RevealHandle!.Value);
            }
            catch (PoolCallException exception)
            {
                fault = exception;
            }

            library.Refuse = null;
            second = await HostRevealAsync(request.RevealHandle!.Value);
            return PooledWorkflowBlockPluginTests.Outputs();
        };

        await RunAsync(library).WaitAsync(HangGuard);

        fault.Should().NotBeNull();
        fault!.Data[BlockFaults.WorkflowCodeKey].Should().Be("secret-unresolved");
        second.GetProperty("values").GetProperty("Authorization").GetString().Should().Be("revealed");
        callbackSends.Should().Be(2);
    }

    [Fact]
    public async Task A_reveal_with_no_answer_fails_with_a_workflow_code_and_so_does_every_later_reveal_while_the_execute_goes_on()
    {
        var library = new Library();
        var faults = new List<PoolCallException>();
        host.Scopes.OnExecute = async (request, _, _) =>
        {
            dropCallbacks = true;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await HostRevealAsync(request.RevealHandle!.Value);
                }
                catch (PoolCallException exception)
                {
                    faults.Add(exception);
                }
            }

            return PooledWorkflowBlockPluginTests.Outputs(("Result", "finished"));
        };

        await RunAsync(library).WaitAsync(HangGuard);

        faults.Select(fault => fault.Data[BlockFaults.WorkflowCodeKey]).Should().Equal(PooledBlockCodes.RevealUnavailable, PooledBlockCodes.RevealUnavailable);
        callbackSends.Should().Be(1);
        library.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task The_session_the_forwarder_holds_for_the_execute_is_released_when_the_execute_ends_and_when_it_fails()
    {
        host.Scopes.OnExecute = (_, _, _) => Task.FromResult(PooledWorkflowBlockPluginTests.Outputs());
        await RunAsync(new Library()).WaitAsync(HangGuard);
        var callId = loopback.Sent.Single().CallId!.Value;
        sessions.Release(callId).Should().BeFalse();

        host.Scopes.OnExecute = (_, _, _) => throw PooledWorkflowBlockPluginTests.BlockFailed(BlockFaults.KindOther, "it threw");
        await PooledWorkflowBlockPluginTests.FailureAsync(() => RunAsync(new Library()));
        sessions.Release(loopback.Sent.Last().CallId!.Value).Should().BeFalse();
    }

    [Fact]
    public async Task A_reveal_after_the_forwarded_execute_ended_is_refused_at_the_host()
    {
        Guid handle = default;
        host.Scopes.OnExecute = (request, _, _) =>
        {
            handle = request.RevealHandle!.Value;
            return Task.FromResult(PooledWorkflowBlockPluginTests.Outputs());
        };
        await RunAsync(new Library()).WaitAsync(HangGuard);

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(() => HostRevealAsync(handle));

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().BeOneOf(HandleCodes.Unknown, PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_block_with_no_sensitive_input_forwards_no_reveal_handle_and_holds_no_session()
    {
        host.Scopes.OnExecute = (_, _, _) => Task.FromResult(PooledWorkflowBlockPluginTests.Outputs());
        var factory = forwarder.Factory();
        await using var run = forwarder.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(forwarder, factory, run);

        host.Scopes.Executed.Single().RevealHandle.Should().BeNull();
        sessions.Release(loopback.Sent.Single().CallId!.Value).Should().BeFalse();
    }
}

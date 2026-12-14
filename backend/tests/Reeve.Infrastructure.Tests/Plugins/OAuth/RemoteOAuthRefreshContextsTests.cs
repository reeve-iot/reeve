using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class RemoteOAuthRefreshContextsTests : IDisposable
{
    private const string Secret = "client-secret-that-must-not-be-logged";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly OAuthRefreshContext Context = new("https://provider.example.com/token", "client-1", Secret);

    private readonly RemotePluginRig rig = new();
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly OAuthRefreshContextHostTarget hostTarget = new();
    private readonly List<(LogLevel Level, string Text)> logged = [];
    private readonly RemoteOAuthRefreshContexts contexts;

    public RemoteOAuthRefreshContextsTests()
    {
        rig.Forward.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => hostTarget.RunAsync(call.Arg<PoolForwardRequest>(), call.Arg<CancellationToken>()));
        manager.GetPlugin(rig.Forward.InstanceId).Returns(rig.Plugin);
        contexts = new RemoteOAuthRefreshContexts(new Lazy<IPluginInstanceManager>(manager), new CapturingLogger(logged));
    }

    public void Dispose() => Remove();

    private Guid InstanceId => rig.Forward.InstanceId;

    private void HostHolds()
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(InstanceId))
        {
            OAuthRefreshContextRegistry.Register(InstanceId, Context);
        }
    }

    private void Remove()
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(InstanceId))
        {
            OAuthRefreshContextRegistry.Remove(InstanceId);
        }
    }

    private void RelayAnswers(ReplicaRelayOutcome outcome) =>
        rig.Forward.SenderRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(outcome);

    [Fact]
    public async Task The_context_the_host_holds_is_read_through_the_forward()
    {
        HostHolds();

        var read = await contexts.ReadAsync(InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().Be(Context);
        logged.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_that_holds_no_context_answers_an_object_without_one_and_nothing_is_read()
    {
        var read = await contexts.ReadAsync(InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        logged.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_that_is_not_a_remote_object_is_not_forwarded()
    {
        manager.GetPlugin(InstanceId).Returns((IReevePlugin?)null);

        var read = await contexts.ReadAsync(InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        rig.Forward.SenderRelay.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync));
    }

    [Theory]
    [InlineData(PoolForwardCodes.Gone)]
    [InlineData(PoolForwardCodes.NotHost)]
    [InlineData(PoolForwardCodes.HostFenced)]
    [InlineData(PoolForwardCodes.NotAdmitted)]
    [InlineData(PoolForwardCodes.BuildMismatch)]
    [InlineData(PoolForwardCodes.TooLarge)]
    [InlineData(PoolForwardWire.Refused)]
    [InlineData(PoolForwardWire.Unreadable)]
    [InlineData(PoolForwardWire.Failed)]
    [InlineData("an-unknown-status")]
    public async Task Every_answer_of_the_host_that_carries_no_context_ends_in_a_warning_and_no_context(string status)
    {
        HostHolds();
        RelayAnswers(new ReplicaRelayOutcome.Answered(PoolForwardWire.Of(status)));

        var read = await contexts.ReadAsync(InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        logged.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        logged.Single().Text.Should().Contain(InstanceId.ToString()).And.NotContain(Secret);
    }

    [Theory]
    [InlineData(nameof(ReplicaRelayOutcome.TargetGone))]
    [InlineData(nameof(ReplicaRelayOutcome.NotTaken))]
    [InlineData(nameof(ReplicaRelayOutcome.NoAnswer))]
    [InlineData(nameof(ReplicaRelayOutcome.Failed))]
    public async Task Every_relay_outcome_that_is_not_an_answer_ends_in_a_warning_and_no_context(string outcome)
    {
        HostHolds();
        RelayAnswers(outcome switch
        {
            nameof(ReplicaRelayOutcome.TargetGone) => new ReplicaRelayOutcome.TargetGone(),
            nameof(ReplicaRelayOutcome.NotTaken) => new ReplicaRelayOutcome.NotTaken(),
            nameof(ReplicaRelayOutcome.NoAnswer) => new ReplicaRelayOutcome.NoAnswer(),
            _ => new ReplicaRelayOutcome.Failed(),
        });

        var read = await contexts.ReadAsync(InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        logged.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_host_that_does_not_admit_the_instance_ends_in_a_warning_and_no_context()
    {
        HostHolds();
        rig.Forward.Plugins.GetPlugin(InstanceId).Returns((IReevePlugin?)null);

        var read = await contexts.ReadAsync(InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        logged.Should().ContainSingle().Which.Text.Should().Contain(PoolForwardCodes.NotAdmitted);
    }

    [Fact]
    public async Task The_cancellation_of_the_caller_is_not_a_failed_read()
    {
        HostHolds();
        using var stop = new CancellationTokenSource();
        rig.Forward.SenderRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                stop.Cancel();
                return Task.FromCanceled<ReplicaRelayOutcome>(call.ArgAt<CancellationToken>(5));
            });

        var read = () => contexts.ReadAsync(InstanceId, stop.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        logged.Should().BeEmpty();
    }

    [Fact]
    public async Task The_answer_the_host_writes_does_not_print_the_secret()
    {
        HostHolds();
        var request = rig.Forward.Request(PoolForwardTargets.OAuthRefreshContextRead);

        var answer = await hostTarget.RunAsync(request, CancellationToken.None);
        var printed = answer.Deserialize(PoolForwardJsonContext.Default.OAuthRefreshContextAnswer)!.ToString();

        answer.GetRawText().Should().Contain(Secret);
        printed.Should().NotContain(Secret);
    }

    private sealed class CapturingLogger(List<(LogLevel, string)> entries) : ILogger<RemoteOAuthRefreshContexts>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Add((logLevel, formatter(state, exception) + exception));
    }
}

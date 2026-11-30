using AwesomeAssertions;
using NSubstitute;
using Xunit;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class ConfigActionRunnerTests
{
    [Fact]
    public async Task Does_not_run_action_when_pin_is_null()
    {
        var (runner, scopes, generations, handle) = Create();
        generations.TryPin().Returns((IGeneration?)null);
        var calls = 0;
        (await runner.TryRunAsync(_ => { calls++; return Task.CompletedTask; }, default)).Should().BeFalse();
        calls.Should().Be(0);
        handle.Received(1).Dispose();
    }

    [Fact]
    public async Task Runs_action_once_and_answers_true_when_pinned()
    {
        var (runner, _, generations, handle) = Create();
        generations.TryPin().Returns(Substitute.For<IGeneration>());
        var calls = 0;
        (await runner.TryRunAsync(_ => { calls++; return Task.CompletedTask; }, default)).Should().BeTrue();
        calls.Should().Be(1);
        handle.Received(1).Dispose();
    }

    [Fact]
    public async Task Keeps_scope_until_action_completes()
    {
        var (runner, _, generations, handle) = Create();
        generations.TryPin().Returns(Substitute.For<IGeneration>());
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = runner.TryRunAsync(async _ => await completion.Task, default);
        handle.DidNotReceive().Dispose();
        completion.SetResult();
        await task;
        handle.Received(1).Dispose();
    }

    [Fact]
    public async Task Ends_scope_when_action_throws()
    {
        var (runner, _, generations, handle) = Create();
        generations.TryPin().Returns(Substitute.For<IGeneration>());
        await runner.Invoking(r => r.TryRunAsync(_ => throw new InvalidOperationException(), default)).Should().ThrowAsync<InvalidOperationException>();
        handle.Received(1).Dispose();
    }

    [Fact]
    public async Task Pins_after_beginning_scope()
    {
        var (runner, scopes, generations, _) = Create();
        generations.TryPin().Returns(Substitute.For<IGeneration>());
        await runner.TryRunAsync(_ => Task.CompletedTask, default);
        Received.InOrder(() => { scopes.BeginUnitOfWork(); generations.TryPin(); });
    }

    [Fact]
    public async Task Begins_a_scope_for_every_action()
    {
        var (runner, scopes, generations, _) = Create();
        generations.TryPin().Returns(Substitute.For<IGeneration>());
        await runner.TryRunAsync(_ => Task.CompletedTask, default);
        await runner.TryRunAsync(_ => Task.CompletedTask, default);
        scopes.Received(2).BeginUnitOfWork();
    }

    private static (IConfigActionRunner Runner, IClusterScopeAccessor Scopes, IClusterGenerations Generations, IClusterScopeHandle Handle) Create()
    {
        var handle = Substitute.For<IClusterScopeHandle>();
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.BeginUnitOfWork().Returns(handle);
        var generations = Substitute.For<IClusterGenerations>();
        return (new ConfigActionRunner(scopes, generations), scopes, generations, handle);
    }
}

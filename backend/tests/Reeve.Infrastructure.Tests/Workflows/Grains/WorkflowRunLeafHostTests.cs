#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunLeafHostTests
{
    [Fact]
    public async Task A_segment_keeps_one_scope_until_it_is_released()
    {
        await using var provider = Provider();
        await using var host = Host(provider);

        var first = host.Services.GetRequiredService<Held>();
        var again = host.Services.GetRequiredService<Held>();
        await host.ReleaseAsync(CancellationToken.None);
        var next = host.Services.GetRequiredService<Held>();

        again.Should().BeSameAs(first);
        first.Disposed.Should().BeTrue();
        next.Should().NotBeSameAs(first);
        next.Disposed.Should().BeFalse();
    }

    [Fact]
    public async Task A_disposed_host_closes_the_scope_it_holds()
    {
        await using var provider = Provider();
        var host = Host(provider);
        var held = host.Services.GetRequiredService<Held>();

        await host.DisposeAsync();

        held.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_release_before_the_first_leaf_opens_nothing()
    {
        await using var provider = Provider();
        await using var host = Host(provider);

        await host.ReleaseAsync(CancellationToken.None);

        provider.GetRequiredService<Opened>().Count.Should().Be(0);
    }

    [Fact]
    public async Task A_delivery_the_check_refuses_closes_the_segment_it_opened()
    {
        var (runner, program, image) = await ParkedOnAFalseCheckAsync();
        await using var provider = Provider();
        var scopes = new CountingScopes(provider.GetRequiredService<IServiceScopeFactory>());
        await using var host = new WorkflowRunLeafHost(runner, scopes);

        var answer = await host.DeliverAsync(program, image, new MachineWakeDelivery("k", null, null), CancellationToken.None);

        answer.Should().BeNull();
        scopes.Created.Should().Be(1);
        scopes.Open.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_wake_that_throws_closes_the_segment_it_opened(bool resume)
    {
        var (runner, program, image) = await ParkedOnAFalseCheckAsync();
        await using var provider = Provider();
        var scopes = new CountingScopes(provider.GetRequiredService<IServiceScopeFactory>());
        await using var host = new WorkflowRunLeafHost(runner, scopes);

        Func<Task> wake = resume
            ? () => host.ResumeAsync(program, image, MachineDue.TimedOut, CancellationToken.None)
            : () => host.DeliverAsync(program, image, new MachineWakeDelivery("unknown", null, null), CancellationToken.None);

        await wake.Should().ThrowAsync<MachineStepException>();
        scopes.Created.Should().Be(1);
        scopes.Open.Should().Be(0);
    }

    private static async Task<(MachineLeafRunner Runner, MachineProgram Program, RunImage Image)> ParkedOnAFalseCheckAsync()
    {
        var clock = TimeProvider.System;
        var plan = new WaitPlan().Trigger("w", ["k"], TimeSpan.FromDays(1), new WorkflowWaitCheck(WaitBlock.ConditionPort.Name));
        var blocks = new RegisteredWorkflowBlocks([new WaitBlock(new RecordingLedger(), plan, clock)]);
        var options = new WorkflowGraphExecutorOptions { TimeProvider = clock };
        var compiled = MachineCompiledWorkflow.Compile(
            MachineGraphs.Chain(new GraphStep("w", WaitBlock.DefaultTypeId) { Config = new Dictionary<string, object?> { ["Condition"] = "expr:false" } }),
            new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty);
        var linked = await compiled.LinkStartAsync(
            MachineLinkGates.AllowAll, new MachineLinkStartChecks(blocks, options, clock.GetUtcNow()), CancellationToken.None);
        var runner = new MachineLeafRunner(
            blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, options, TimeSpan.FromSeconds(5), null, compiled.Compilation);
        var program = linked.Program;
        var policy = runner.PolicyFor(program);
        var start = new MachineRunStart(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, object?>(), null, null, [], null, null);
        var image = MachineCore.Start(linked, policy, start, clock.GetUtcNow()).Image;
        var invoke = (InvokeLeaf)MachineCore.Decide(program, policy, image, clock.GetUtcNow());
        image = MachineCore.Apply(program, policy, image, new LeafStarted(invoke.Node), clock.GetUtcNow()).Image;
        await using var services = new ServiceCollection().BuildServiceProvider();
        var waits = await runner.RunAsync(program, image, invoke, services, CancellationToken.None);
        return (runner, program, MachineCore.Apply(program, policy, image, waits, clock.GetUtcNow()).Image);
    }

    private sealed class CountingScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public int Created { get; private set; }

        public int Open { get; private set; }

        public IServiceScope CreateScope()
        {
            Created++;
            Open++;
            return new Scope(this, inner.CreateScope());
        }

        private sealed class Scope(CountingScopes scopes, IServiceScope inner) : IServiceScope
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;

            public void Dispose()
            {
                scopes.Open--;
                inner.Dispose();
            }
        }
    }

    private static ServiceProvider Provider() =>
        new ServiceCollection().AddSingleton<Opened>().AddScoped<Held>().BuildServiceProvider();

    private static WorkflowRunLeafHost Host(ServiceProvider provider) => new(
        new MachineLeafRunner(
            new RegisteredWorkflowBlocks([]), NullLoggerFactory.Instance, NullHelperResolver.Instance,
            new WorkflowGraphExecutorOptions { TimeProvider = TimeProvider.System }, TimeSpan.FromSeconds(5)),
        provider.GetRequiredService<IServiceScopeFactory>());

    private sealed class Opened
    {
        public int Count { get; set; }
    }

    private sealed class Held : IAsyncDisposable
    {
        public Held(Opened opened) => opened.Count++;

        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

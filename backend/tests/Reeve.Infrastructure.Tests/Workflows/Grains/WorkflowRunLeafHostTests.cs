#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Machine;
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

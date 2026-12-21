#pragma warning disable RWMACHINE001
using System.Collections.Immutable;
using System.Net.Http;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations.Scripting;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class TriggerChainOfTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid X = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    private static WorkflowBlockContext Context(IReadOnlyList<Guid>? startChain) => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new ServiceCollection().BuildServiceProvider(),
        StartChain = startChain,
    };

    [Fact]
    public void A_start_chain_puts_the_newest_workflow_on_top_as_a_push_does()
    {
        var chain = ScriptHostServices.TriggerChainOf(Context([A, B]));

        chain.Peek().Should().Be(B);
        chain.Should().Equal(B, A);
    }

    [Fact]
    public async Task A_start_chain_wins_over_the_ambient_chain_of_the_calling_flow()
    {
        var chain = await ScriptHostServices.WithTriggerChainAsync(
            ImmutableStack.Create(X), () => Task.FromResult(ScriptHostServices.TriggerChainOf(Context([A, B]))));

        chain.Should().Equal(B, A);
    }

    [Fact]
    public async Task An_empty_start_chain_is_a_machine_run_that_started_with_none_and_ignores_the_ambient_chain()
    {
        var chain = await ScriptHostServices.WithTriggerChainAsync(
            ImmutableStack.Create(X), () => Task.FromResult(ScriptHostServices.TriggerChainOf(Context([]))));

        chain.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task No_start_chain_selects_the_ambient_chain_of_the_one_x_run()
    {
        var chain = await ScriptHostServices.WithTriggerChainAsync(
            ImmutableStack.Create(X), () => Task.FromResult(ScriptHostServices.TriggerChainOf(Context(null))));

        chain.Should().Equal(X);
    }

    [Fact]
    public void No_start_chain_and_no_ambient_chain_is_empty()
    {
        ScriptHostServices.TriggerChainOf(Context(null)).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task A_chain_restored_from_a_start_chain_of_ten_refuses_a_trigger_with_the_one_x_text()
    {
        var workflows = Substitute.For<IWorkflowService>();
        var provider = new ServiceCollection().AddScoped(_ => workflows).BuildServiceProvider();
        var host = new ScriptHostServices(
            Guid.NewGuid(), Guid.NewGuid(), NullLogger.Instance, provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IHttpClientFactory>());
        var chain = ScriptHostServices.TriggerChainOf(Context([.. Enumerable.Range(0, 10).Select(_ => Guid.NewGuid())]));

        var act = () => ScriptHostServices.WithTriggerChainAsync(chain, () => host.TriggerWorkflowAsync(Guid.NewGuid()));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Workflow trigger chain exceeded the maximum depth of 10. Possible runaway recursion.");
    }

    [Fact]
    public async Task A_chain_restored_from_a_start_chain_naming_the_target_refuses_a_trigger_as_a_cycle()
    {
        var workflows = Substitute.For<IWorkflowService>();
        var provider = new ServiceCollection().AddScoped(_ => workflows).BuildServiceProvider();
        var host = new ScriptHostServices(
            Guid.NewGuid(), Guid.NewGuid(), NullLogger.Instance, provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IHttpClientFactory>());
        var chain = ScriptHostServices.TriggerChainOf(Context([A, B]));

        var act = () => ScriptHostServices.WithTriggerChainAsync(chain, () => host.TriggerWorkflowAsync(A));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"Workflow trigger cycle detected: workflow '{A}' is already running on this trigger chain.");
    }
}

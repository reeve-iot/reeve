using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Xunit;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class SuspensionStatePayloadPinTests
{
    [Fact]
    public void Push_is_nestable_and_restores_previous_on_dispose()
    {
        var a = new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() };
        var b = new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() };

        WorkflowVersionPinScope.Current.Should().BeNull();

        using (WorkflowVersionPinScope.Push(a))
        {
            WorkflowVersionPinScope.Current.Should().BeSameAs(a);

            using (WorkflowVersionPinScope.Push(b))
            {
                WorkflowVersionPinScope.Current.Should().BeSameAs(b);
            }

            WorkflowVersionPinScope.Current.Should().BeSameAs(a);
        }

        WorkflowVersionPinScope.Current.Should().BeNull();
    }

    [Fact]
    public async Task Push_restores_previous_across_await_boundaries()
    {
        var outer = new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() };
        var inner = new Dictionary<Guid, Guid> { [Guid.NewGuid()] = Guid.NewGuid() };

        WorkflowVersionPinScope.Current.Should().BeNull();

        using (WorkflowVersionPinScope.Push(outer))
        {
            await Task.Yield();
            WorkflowVersionPinScope.Current.Should().BeSameAs(outer);

            await NestedPushAndDispose(inner);

            await Task.Yield();
            WorkflowVersionPinScope.Current.Should().BeSameAs(outer);
        }

        await Task.Yield();
        WorkflowVersionPinScope.Current.Should().BeNull();
    }

    private static async Task NestedPushAndDispose(IReadOnlyDictionary<Guid, Guid> inner)
    {
        await Task.Yield();
        using (WorkflowVersionPinScope.Push(inner))
        {
            await Task.Yield();
            WorkflowVersionPinScope.Current.Should().BeSameAs(inner);
        }
        await Task.Yield();
    }
}

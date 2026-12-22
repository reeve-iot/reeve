using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class PluginOperationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_failed_operation_carries_its_reason_and_the_time_it_ended()
    {
        var operation = Started();

        operation.Fail("pool_refused", "The pool refused the build.", Now.AddMinutes(1));

        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.ReasonCode.Should().Be("pool_refused");
        operation.Reason.Should().Be("The pool refused the build.");
        operation.FinishedUtc.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void A_reason_longer_than_the_column_is_cut()
    {
        var operation = Started();

        operation.Fail("pool_refused", new string('x', PluginOperation.ReasonLength + 1), Now);

        operation.Reason.Should().HaveLength(PluginOperation.ReasonLength);
    }

    [Fact]
    public void An_ended_operation_takes_no_further_phase()
    {
        var operation = Started();
        operation.Finish(Now);

        var enter = () => operation.EnterPool(Now);

        enter.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_type_id_in_another_form_is_refused()
    {
        var create = () => new PluginOperation(PluginOperationKind.Install, "Acme.Matter", null, null, "1.0.0", Guid.NewGuid(), "replica-a", Now);

        create.Should().Throw<ArgumentException>();
    }

    private static PluginOperation Started() =>
        new(PluginOperationKind.Install, "acme.matter", Guid.NewGuid(), null, "1.0.0", Guid.NewGuid(), "replica-a", Now);
}

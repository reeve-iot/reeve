using AwesomeAssertions;
using Xunit;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class DeferredActivationAcrossTypesTests
{
    [Fact]
    public void Activates_when_inputs_are_unchanged_and_installs_with_current_generation()
    {
        var store = new FakeGenerationStore();
        var built = store.Publish(("main", new object()), ("dep", new object()));
        var current = store.Publish(("unrelated", new object()));
        object? installed = null;
        DeferredActivation.ActivateAcrossTypes(store, built, "main", ["dep"], generation => installed = generation).Should().BeTrue();
        installed.Should().BeSameAs(current);
    }

    [Fact]
    public void Changed_other_type_refuses_install_even_when_activation_was_current()
    {
        var store = new FakeGenerationStore();
        var built = store.Publish(("main", new object()), ("dep", new object()));
        store.Publish(("dep", new object()));
        var calls = 0;
        DeferredActivation.ActivateAcrossTypes(store, built, "main", ["dep"], _ => calls++).Should().BeFalse();
        store.Activations.Should().Be(1);
        calls.Should().Be(0);
    }

    [Fact]
    public void Superseded_activating_type_does_not_install()
    {
        var store = new FakeGenerationStore();
        var built = store.Publish(("main", new object()), ("dep", new object()));
        store.Publish(("main", new object()));
        var calls = 0;
        DeferredActivation.ActivateAcrossTypes(store, built, "main", ["dep"], _ => calls++).Should().BeFalse();
        calls.Should().Be(0);
    }
}

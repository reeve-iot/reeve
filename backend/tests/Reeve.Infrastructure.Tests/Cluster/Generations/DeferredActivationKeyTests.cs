using AwesomeAssertions;
using Xunit;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class DeferredActivationKeyTests
{
    private sealed record KeyState(string Revision);

    [Fact]
    public void Activates_on_the_generation_it_was_built_on()
    {
        var store = new FakeGenerationStore();
        var key = new KeyState("a");
        var built = store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key }));
        IGeneration? installed = null;
        DeferredActivation.ActivateKey<Dictionary<string, KeyState>, KeyState>(store, built, "items", state => state.GetValueOrDefault("x"), key, generation => installed = generation).Should().BeTrue();
        installed.Should().BeSameAs(built);
        store.Activations.Should().Be(1);
    }

    [Fact]
    public void Installs_current_when_another_aggregate_type_changed()
    {
        var store = new FakeGenerationStore();
        var key = new KeyState("a");
        var built = store.Publish(
            ("items", new Dictionary<string, KeyState> { ["x"] = key }),
            ("other", new object()));
        var latest = store.Publish(("other", new object()));
        IGeneration? installed = null;

        DeferredActivation.ActivateKey<Dictionary<string, KeyState>, KeyState>(store, built, "items", state => state.GetValueOrDefault("x"), key, generation => installed = generation).Should().BeTrue();

        installed.Should().BeSameAs(latest);
    }

    [Fact]
    public void Refusal_retries_on_current_when_the_key_identity_survives()
    {
        var store = new FakeGenerationStore();
        var key = new KeyState("a");
        var built = store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key }));
        var latest = store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key, ["y"] = new KeyState("b") }));
        IGeneration? installed = null;
        DeferredActivation.ActivateKey<Dictionary<string, KeyState>, KeyState>(store, built, "items", state => state.GetValueOrDefault("x"), key, generation => installed = generation).Should().BeTrue();
        installed.Should().BeSameAs(latest);
    }

    [Fact]
    public void Changed_or_removed_key_drops_the_result()
    {
        foreach (var replacement in new Dictionary<string, KeyState>?[] { new() { ["x"] = new KeyState("a") }, new() })
        {
            var store = new FakeGenerationStore();
            var key = new KeyState("a");
            var built = store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key }));
            store.Publish(("items", replacement!));
            var calls = 0;
            DeferredActivation.ActivateKey<Dictionary<string, KeyState>, KeyState>(store, built, "items", state => state.GetValueOrDefault("x"), key, _ => calls++).Should().BeFalse();
            calls.Should().Be(0);
        }
    }

    [Fact]
    public void Publish_between_read_and_activation_is_retried()
    {
        var store = new FakeGenerationStore();
        var key = new KeyState("a");
        var built = store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key }));
        FakeGeneration? latest = null;
        store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key, ["y"] = new KeyState("b") }));
        store.OnNextCurrentReadOutsideActivation = () => latest = store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key, ["y"] = new KeyState("c") }));
        IGeneration? installed = null;
        DeferredActivation.ActivateKey<Dictionary<string, KeyState>, KeyState>(store, built, "items", state => state.GetValueOrDefault("x"), key, generation => installed = generation).Should().BeTrue();
        installed.Should().BeSameAs(latest);
    }

    [Fact]
    public void Publish_changing_key_between_read_and_activation_drops_result()
    {
        var store = new FakeGenerationStore();
        var key = new KeyState("a");
        var built = store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key }));
        store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = key, ["y"] = new KeyState("b") }));
        store.OnNextCurrentReadOutsideActivation = () => store.Publish(("items", new Dictionary<string, KeyState> { ["x"] = new KeyState("b") }));
        var calls = 0;
        DeferredActivation.ActivateKey<Dictionary<string, KeyState>, KeyState>(store, built, "items", state => state.GetValueOrDefault("x"), key, _ => calls++).Should().BeFalse();
        calls.Should().Be(0);
    }
}

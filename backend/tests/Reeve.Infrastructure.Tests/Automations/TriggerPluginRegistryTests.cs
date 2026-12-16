using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerPluginRegistryTests
{
    private sealed class FakeTriggerFactory(string id) : ITriggerPluginFactory
    {
        public string TriggerTypeId { get; } = id;
        public string DisplayName => TriggerTypeId;
        public string Description => string.Empty;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => throw new NotSupportedException();
    }

    private static TriggerPluginRegistry Empty() =>
        new(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>());

    [Fact]
    public void Register_is_last_writer_wins_for_the_same_id()
    {
        var registry = Empty();
        var v1 = new FakeTriggerFactory("acme.cron");
        var v2 = new FakeTriggerFactory("acme.cron");

        registry.Register(v1);
        registry.Register(v2);

        registry.Find("acme.cron").Should().BeSameAs(v2,
            "TriggerPluginRegistry semantics are last-writer-wins (an UPDATE re-install replaces in place)");
    }

    [Fact]
    public void Unregister_removes_a_trigger_so_Find_returns_null()
    {
        var registry = Empty();
        registry.Register(new FakeTriggerFactory("acme.cron"));

        registry.Unregister("acme.cron").Should().BeTrue();

        registry.Find("acme.cron").Should().BeNull();
        registry.Unregister("acme.cron").Should().BeFalse("removing an absent id is a no-op");
    }

    [Fact]
    public async Task Register_and_Find_are_safe_under_concurrent_access()
    {
        var registry = Empty();
        const int writers = 8;
        const int perWriter = 250;

        var writeTasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                registry.Register(new FakeTriggerFactory($"trigger.{w}.{i}"));
            }
        }));

        var readTask = Task.Run(() =>
        {
            for (var i = 0; i < writers * perWriter; i++)
            {
                _ = registry.GetAll().Count;
                _ = registry.Find($"trigger.0.{i % perWriter}");
            }
        });

        await Task.WhenAll(writeTasks.Append(readTask));

        registry.GetAll().Should().HaveCount(writers * perWriter);
    }

    [Fact]
    public void An_owner_registers_and_replaces_its_own_trigger_type()
    {
        var registry = Empty();
        var first = new FakeTriggerFactory("acme.pooled");
        var second = new FakeTriggerFactory("acme.pooled");

        registry.TryRegisterOwned("acme", first, out var firstRefusal).Should().BeTrue();
        registry.TryRegisterOwned("acme", second, out var secondRefusal).Should().BeTrue();

        firstRefusal.Should().BeNull();
        secondRefusal.Should().BeNull();
        registry.Find("acme.pooled").Should().BeSameAs(second);
    }

    [Fact]
    public void An_id_registered_without_an_owner_is_refused_to_an_owner_naming_the_id()
    {
        var registry = Empty();
        var builtIn = new FakeTriggerFactory("acme.builtin");
        registry.Register(builtIn);

        registry.TryRegisterOwned("acme", new FakeTriggerFactory("acme.builtin"), out var refusal).Should().BeFalse();

        refusal.Should().Contain("acme.builtin").And.Contain("belongs to a built-in trigger");
        registry.Find("acme.builtin").Should().BeSameAs(builtIn);
    }

    [Fact]
    public void An_id_of_another_owner_is_refused()
    {
        var registry = Empty();
        var theirs = new FakeTriggerFactory("acme.shared");
        registry.TryRegisterOwned("other", theirs, out _).Should().BeTrue();

        registry.TryRegisterOwned("acme", new FakeTriggerFactory("acme.shared"), out var refusal).Should().BeFalse();

        refusal.Should().Contain("acme.shared").And.Contain("other");
        registry.Find("acme.shared").Should().BeSameAs(theirs);
    }

    [Fact]
    public void Unregistering_an_owner_removes_only_its_types_and_answers_their_ids()
    {
        var registry = Empty();
        registry.TryRegisterOwned("acme", new FakeTriggerFactory("acme.one"), out _);
        registry.TryRegisterOwned("acme", new FakeTriggerFactory("acme.two"), out _);
        registry.TryRegisterOwned("other", new FakeTriggerFactory("other.one"), out _);
        registry.Register(new FakeTriggerFactory("plain.one"));

        var removed = registry.UnregisterOwned("acme");

        removed.Should().BeEquivalentTo("acme.one", "acme.two");
        registry.Find("acme.one").Should().BeNull();
        registry.Find("acme.two").Should().BeNull();
        registry.Find("other.one").Should().NotBeNull();
        registry.Find("plain.one").Should().NotBeNull();
        registry.UnregisterOwned("acme").Should().BeEmpty();
    }

    [Fact]
    public void An_unowned_registration_of_an_owned_trigger_id_is_refused_and_leaves_the_owner()
    {
        var registry = Empty();
        var owned = new FakeTriggerFactory("acme.one");
        registry.TryRegisterOwned("acme", owned, out _).Should().BeTrue();

        var register = () => registry.Register(new FakeTriggerFactory("acme.one"));

        register.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("acme.one").And.Contain("acme");
        registry.Find("acme.one").Should().BeSameAs(owned);
        registry.OwnedBy("acme").Should().Equal("acme.one");
        registry.UnregisterOwned("acme").Should().Equal("acme.one");
    }
}

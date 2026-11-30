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
}

using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class NativeBootLedgerTests
{
    [Fact]
    public void A_kind_written_after_boot_moves_that_kind_alone()
    {
        var ledger = new NativeBootLedger();
        ledger.RecordPartsLoaded("acme.sink", PluginPartKinds.WorkflowBlocks | PluginPartKinds.Triggers, "1.0.0");

        ledger.RecordPartsLoaded("ACME.sink", PluginPartKinds.WorkflowBlocks, "2.0.0");

        ledger.RegisteredPartsOf("acme.sink")!.BehindOf(PluginPartKinds.None, "2.0.0").Should().Be(PluginPartKinds.Triggers);
    }

    [Fact]
    public void A_kind_unloaded_after_boot_is_no_longer_loaded_and_the_others_stay()
    {
        var ledger = new NativeBootLedger();
        ledger.RecordPartsLoaded("acme.sink", PluginPartKinds.WorkflowBlocks | PluginPartKinds.Triggers, "1.0.0");

        ledger.RecordPartsUnloaded("acme.sink", PluginPartKinds.WorkflowBlocks);

        ledger.RegisteredPartsOf("acme.sink")!.Loaded.Should().Be(PluginPartKinds.Triggers);
    }

    [Fact]
    public async Task Kinds_of_one_type_written_at_once_by_concurrent_writers_are_never_lost()
    {
        var ledger = new NativeBootLedger();
        var types = Enumerable.Range(0, 200).Select(i => $"type-{i}").ToArray();
        var kinds = new[]
        {
            PluginPartKinds.WorkflowBlocks, PluginPartKinds.Triggers, PluginPartKinds.AlertSubscribers,
        };
        var all = kinds.Aggregate(PluginPartKinds.None, (sum, kind) => sum | kind);
        using var start = new Barrier(kinds.Length);
        using var done = new CancellationTokenSource();
        var lostWhileRead = 0;

        var reader = Task.Factory.StartNew(() =>
        {
            var seen = new PluginPartKinds[types.Length];
            while (!done.IsCancellationRequested)
            {
                for (var i = 0; i < types.Length; i++)
                {
                    var loaded = ledger.RegisteredPartsOf(types[i])?.Loaded ?? PluginPartKinds.None;
                    if ((seen[i] & ~loaded) != PluginPartKinds.None)
                        Interlocked.Increment(ref lostWhileRead);
                    seen[i] |= loaded;
                }
            }
        }, TaskCreationOptions.LongRunning);
        var writers = kinds.Select(kind => Task.Factory.StartNew(() =>
        {
            foreach (var type in types)
            {
                start.SignalAndWait();
                ledger.RecordPartsLoaded(type, kind, "2.0.0");
            }
        }, TaskCreationOptions.LongRunning)).ToArray();

        await Task.WhenAll(writers);
        await done.CancelAsync();
        await reader;

        lostWhileRead.Should().Be(0);
        types.Should().NotBeEmpty().And.OnlyContain(type => ledger.RegisteredPartsOf(type)!.Loaded == all);
    }
}

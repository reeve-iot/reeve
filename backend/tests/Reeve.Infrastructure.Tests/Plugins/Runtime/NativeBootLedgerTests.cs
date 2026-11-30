using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class NativeBootLedgerTests
{
    [Fact]
    public void A_recorded_context_is_reported_while_it_lives_and_is_not_kept_alive_by_the_ledger()
    {
        var ledger = new NativeBootLedger();

        var reportedWhileAlive = RecordAndLookUp(ledger, "acme.sink", out var weak);

        reportedWhileAlive.Should().BeTrue("a context the registrations still hold is the one the ledger names");
        CollectUntil(() => !weak.IsAlive).Should().BeTrue("the ledger must not be what keeps a replaced boot context loaded");
        ledger.BootOnlyPartContexts.ContainsKey("acme.sink").Should().BeFalse();
    }

    [Fact]
    public void A_kind_written_after_boot_moves_that_kind_alone()
    {
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts("acme.sink", BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.Triggers, "1.0.0");

        ledger.RecordPartsLoaded("ACME.sink", BootOnlyPartKinds.WorkflowBlocks, "2.0.0");

        ledger.BootOnlyPartsOf("acme.sink")!.BehindOf(BootOnlyPartKinds.None, "2.0.0").Should().Be(BootOnlyPartKinds.Triggers);
    }

    [Fact]
    public void A_kind_written_after_boot_leaves_the_boot_context_kept_by_design_at_its_boot_version()
    {
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts("acme.sink", BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.Triggers, "1.0.0");

        ledger.RecordPartsLoaded("acme.sink", BootOnlyPartKinds.WorkflowBlocks, "2.0.0");
        ledger.RecordPartsUnloaded("acme.sink", BootOnlyPartKinds.Triggers);

        PluginRegistry.IsSameBootContext("acme.sink", typeof(NativeBootLedgerTests).Assembly, ledger.BootOnlyPartContexts)
            .Should().BeTrue();
        ledger.BootOnlyPartVersions["acme.sink"].Should().Be("1.0.0");
    }

    [Fact]
    public void A_kind_unloaded_after_boot_is_no_longer_loaded_and_the_others_stay()
    {
        var ledger = new NativeBootLedger();
        ledger.RecordBootOnlyParts("acme.sink", BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.Triggers, "1.0.0");

        ledger.RecordPartsUnloaded("acme.sink", BootOnlyPartKinds.WorkflowBlocks);

        ledger.BootOnlyPartsOf("acme.sink")!.Loaded.Should().Be(BootOnlyPartKinds.Triggers);
    }

    [Fact]
    public async Task Kinds_of_one_type_written_at_once_by_concurrent_writers_are_never_lost()
    {
        var ledger = new NativeBootLedger();
        var types = Enumerable.Range(0, 200).Select(i => $"type-{i}").ToArray();
        var kinds = new[]
        {
            BootOnlyPartKinds.WorkflowBlocks, BootOnlyPartKinds.Triggers, BootOnlyPartKinds.AlertSubscribers,
        };
        var all = kinds.Aggregate(BootOnlyPartKinds.None, (sum, kind) => sum | kind);
        using var start = new Barrier(kinds.Length);
        using var done = new CancellationTokenSource();
        var lostWhileRead = 0;

        var reader = Task.Factory.StartNew(() =>
        {
            var seen = new BootOnlyPartKinds[types.Length];
            while (!done.IsCancellationRequested)
            {
                for (var i = 0; i < types.Length; i++)
                {
                    var loaded = ledger.BootOnlyPartsOf(types[i])?.Loaded ?? BootOnlyPartKinds.None;
                    if ((seen[i] & ~loaded) != BootOnlyPartKinds.None)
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
        types.Should().NotBeEmpty().And.OnlyContain(type => ledger.BootOnlyPartsOf(type)!.Loaded == all);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RecordAndLookUp(NativeBootLedger ledger, string typeId, out WeakReference weak)
    {
        var context = new AssemblyLoadContext("ledger-test-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        weak = new WeakReference(context);
        ledger.RecordBootOnlyParts(typeId, BootOnlyPartKinds.WorkflowBlocks, "1.0.0", context);
        return ledger.BootOnlyPartContexts.TryGetValue(typeId, out var found) && ReferenceEquals(found, context);
    }

    private static bool CollectUntil(Func<bool> done)
    {
        for (var i = 0; i < 20 && !done(); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return done();
    }
}

using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class FixtureProbeTests
{
    private const int WritersPerContext = 4;
    private const int LinesPerWriter = 250;

    [Fact]
    public async Task Concurrent_writers_in_separate_load_contexts_each_keep_every_line()
    {
        using var probe = new ProbeFile();
        var assemblyPath = PoolFixtureAssemblies.PathOf("PluginForPool");
        var contexts = new[] { new AssemblyLoadContext("probe-a", isCollectible: true), new AssemblyLoadContext("probe-b", isCollectible: true) };
        try
        {
            var writes = contexts
                .Select(context => context.LoadFromAssemblyPath(assemblyPath).GetType("PluginForPool.FixtureProbe")!.GetMethod("Write", BindingFlags.Public | BindingFlags.Static)!)
                .ToArray();
            using var start = new Barrier(writes.Length * WritersPerContext);
            var tasks = new List<Task>();
            for (var context = 0; context < writes.Length; context++)
            {
                for (var writer = 0; writer < WritersPerContext; writer++)
                {
                    var write = writes[context];
                    var prefix = $"c{context}w{writer}-";
                    tasks.Add(Task.Factory.StartNew(
                        () =>
                        {
                            start.SignalAndWait();
                            for (var line = 0; line < LinesPerWriter; line++)
                            {
                                write.Invoke(null, [probe.Path, prefix + line]);
                            }
                        },
                        TaskCreationOptions.LongRunning));
                }
            }

            await Guarded.For(Task.WhenAll(tasks), "every writer to finish");

            var expected = Enumerable.Range(0, writes.Length)
                .SelectMany(context => Enumerable.Range(0, WritersPerContext).SelectMany(writer => Enumerable.Range(0, LinesPerWriter).Select(line => $"c{context}w{writer}-{line}")));
            probe.Lines().Should().BeEquivalentTo(expected);
        }
        finally
        {
            foreach (var context in contexts)
            {
                context.Unload();
            }
        }
    }
}

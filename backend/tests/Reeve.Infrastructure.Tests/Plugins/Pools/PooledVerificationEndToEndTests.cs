using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledVerificationEndToEndTests
{
    private const string FixtureTypeId = PooledBlockEngineRig.FixtureTypeId;
    private const string CountingBlockId = "blocks-only.counting";
    private const string LazyDependencyTypeId = "lazy-dependency";

    private static readonly TimeSpan Guard = PoolHostContainer.Guard;

    private static readonly string FixturePath = PoolFixtureAssemblies.PathOf("PluginForPool");

    private static readonly string LazyDependencyPath = PoolFixtureAssemblies.PathOf("PluginWithLazyDependency");

    private static readonly string BlocksOnlyPath = PoolFixtureAssemblies.PathOf("PluginWithBlocksOnly");

    private static readonly string ReplacementPath = PoolFixtureAssemblies.PathOf("PluginWithTrigger");

    [Fact]
    public async Task An_instance_of_a_mismatching_plugin_is_not_created_and_faults_with_the_mismatch()
    {
        await using var container = PoolHostContainer.Build(new PoolHostContainerOptions { CaptureCreates = true });
        await container.StartAsync();
        await container.ReplicaAsync();
        var writtenForAnotherAssembly = DeclarationOf(LazyDependencyPath, LazyDependencyTypeId);
        var factory = container.Services.GetRequiredService<PooledPluginFactories>().Create(FixtureTypeId, "1.0.0", FixturePath, writtenForAnotherAssembly);
        var plugin = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(() => plugin.StartAsync(CancellationToken.None)).WaitAsync(Guard);

        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        refused.Message.Should().StartWith($"{PluginCallCodes.DeclarationMismatch}: ").And.Contain("factory");
        container.Creates.Created.Should().BeEmpty("the pool is asked to create nothing from an assembly that does not match its manifest");
        container.Services.GetRequiredService<IPooledTypeVerification>().RefusalOf(FixtureTypeId)!.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
    }

    [Fact]
    public async Task A_block_of_a_mismatching_plugin_is_withdrawn_after_its_first_execution_is_refused()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync();
        var verification = rig.Container.Services.GetRequiredService<IPooledTypeVerification>();
        verification.Refused += rig.Registrar.Withdraw;
        var mismatching = rig.Owner(FixtureTypeId, PooledBlockEngineRig.FixturePath, "1.0.0") with { Declared = DeclarationOf(BlocksOnlyPath, FixtureTypeId) };
        var swap = rig.Registrar.Prepare(mismatching, mismatching.Version);
        swap.Blocks!.Complete([], null, rig.Registrar.CommitMakingCurrent(mismatching, RegistryCommits.Immediate));
        rig.Registry.Find(CountingBlockId).Should().BeOfType<PooledWorkflowBlockFactory>();

        await rig.RunAsync(rig.Flow()
            .Block("count", CountingBlockId, new Dictionary<string, object?> { ["Count"] = 1 }, new { }, new { policy = "EmitError" })
            .Capture("failed", "count", new Take("Message", "_error", "$.message")));
        await rig.Registrar.Withdrawn(FixtureTypeId).WaitAsync(Guard);

        ((string)rig.Capture.Of("failed")["Message"]!).Should().Contain(PluginCallCodes.DeclarationMismatch);
        rig.Registry.Find(CountingBlockId).Should().BeNull();
        verification.RefusalOf(FixtureTypeId)!.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
    }

    [Fact]
    public async Task An_assembly_replaced_on_disk_is_refused_on_the_next_pool_process()
    {
        using var installed = new InstalledCopy(FixturePath);
        await using var container = PoolHostContainer.Build(new PoolHostContainerOptions());
        await container.StartAsync();
        var firstProcess = await container.ReplicaAsync();
        var declared = DeclarationOf(FixturePath, FixtureTypeId);
        var factory = container.Services.GetRequiredService<PooledPluginFactories>().Create(FixtureTypeId, "1.0.0", installed.AssemblyPath, declared);
        var running = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);
        await running.StartAsync(CancellationToken.None).WaitAsync(Guard);
        await running.DisposeAsync();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        firstProcess.Lost.Register(() => lost.TrySetResult());
        var launches = container.Launcher.Launched.Count;
        PooledBlockEngineRig.KillPool(firstProcess);
        await lost.Task.WaitAsync(Guard);
        await container.Launcher.WaitForLaunchesAsync(launches + 1).WaitAsync(Guard);
        var secondProcess = await container.ReplicaAsync();
        installed.ReplaceWith(ReplacementPath);

        var next = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);
        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(() => next.StartAsync(CancellationToken.None)).WaitAsync(Guard);

        secondProcess.ReplicaId.Should().NotBe(firstProcess.ReplicaId);
        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        refused.Message.Should().StartWith($"{PluginCallCodes.DeclarationMismatch}: ").And.Contain("factory");
        container.Services.GetRequiredService<IPooledTypeVerification>().RefusalOf(FixtureTypeId)!.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
    }

    private static PluginDeclaration DeclarationOf(string assemblyPath, string pluginTypeId) =>
        PluginDeclarations.Of(new PluginTypeDescriber().Describe(new DescribeTypeRequest(assemblyPath, pluginTypeId)));

    private sealed class InstalledCopy : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "pooled-verification-" + Guid.NewGuid().ToString("N"));

        public InstalledCopy(string assemblyPath)
        {
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(assemblyPath)!))
            {
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            }

            AssemblyPath = Path.Combine(directory, Path.GetFileName(assemblyPath));
        }

        public string AssemblyPath { get; }

        public void ReplaceWith(string otherAssemblyPath)
        {
            var staged = AssemblyPath + ".replacement";
            File.Copy(otherAssemblyPath, staged);
            File.SetLastWriteTimeUtc(staged, DateTime.UtcNow.AddMinutes(5));
            File.Move(staged, AssemblyPath, overwrite: true);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

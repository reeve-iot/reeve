using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginPackaging.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

public sealed class PoolTypeHostTests
{
    private const string NoAssembly = "/nonexistent/plugin.dll";

    [Fact]
    public async Task Two_scopes_of_one_type_share_one_load_context_and_an_instance_has_its_own()
    {
        var typeContexts = new List<WeakReference>();
        var instanceContexts = 0;
        await using var rig = await PoolRig.StartAsync(
            contextCreated: _ => Interlocked.Increment(ref instanceContexts),
            typeContextCreated: context => typeContexts.Add(new WeakReference(context)));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(first);
        await rig.OpenScopeAsync(second);

        var one = await rig.ProbeAsync(first);
        var two = await rig.ProbeAsync(second);
        await rig.CreateAsync(rig.CreateRequest(Guid.NewGuid()));
        var three = await rig.ProbeAsync(first);

        typeContexts.Should().HaveCount(1);
        instanceContexts.Should().Be(1);
        (one.Count, two.Count, three.Count).Should().Be((1, 2, 3));
        two.ObjectId.Should().Be(one.ObjectId);
    }

    [Fact]
    public async Task A_newer_assembly_gets_its_own_context_and_the_old_one_is_retired_when_its_last_scope_closes()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var old = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await rig.OpenScopeAsync(old, "sha-old");
        (await rig.ProbeAsync(old)).Count.Should().Be(1);

        await rig.OpenScopeAsync(newer, "sha-new");

        (await rig.ProbeAsync(old)).Count.Should().Be(2);
        (await rig.ProbeAsync(newer)).Count.Should().Be(1);
        rig.Types.ContextCount.Should().Be(2);
        await rig.CloseScopeAsync(old);

        rig.Types.ContextCount.Should().Be(1);
        await Unloaded.WaitAsync(created[0], "the context of the old assembly");
        (await rig.ProbeAsync(newer)).Count.Should().Be(2);
    }

    [Fact]
    public async Task The_context_opened_last_is_not_retired_when_its_last_scope_closes()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = Guid.NewGuid();
        await rig.OpenScopeAsync(first);
        (await rig.ProbeAsync(first)).Count.Should().Be(1);
        await rig.CloseScopeAsync(first);

        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(second);

        (await rig.ProbeAsync(second)).Count.Should().Be(2);
        rig.Types.ContextCount.Should().Be(1);
    }

    [Fact]
    public async Task Release_retires_a_type_once_its_scopes_are_closed()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var first = Guid.NewGuid();
        await rig.OpenScopeAsync(first);
        (await rig.ProbeAsync(first)).Count.Should().Be(1);

        await rig.ReleaseTypeAsync("POOL-fixture");

        rig.Types.ContextCount.Should().Be(1);
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(second);
        (await rig.ProbeAsync(second)).Count.Should().Be(1);
        (await rig.ProbeAsync(first)).Count.Should().Be(2);
        rig.Types.ContextCount.Should().Be(2);
        await rig.CloseScopeAsync(first);
        rig.Types.ContextCount.Should().Be(1);
        await Unloaded.WaitAsync(created[0], "the released context");
        await rig.CloseScopeAsync(second);
        await rig.ReleaseTypeAsync("pool-fixture");
        rig.Types.ContextCount.Should().Be(0);
        await Unloaded.WaitAsync(created[1], "the context of a type released without a scope");
    }

    [Fact]
    public async Task An_open_whose_call_was_cancelled_before_it_was_admitted_opens_no_scope()
    {
        var guard = TimeSpan.FromSeconds(60);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: _ =>
        {
            entered.TrySetResult();
            proceed.Wait(guard).Should().BeTrue("the open was released");
        });
        var binding = Guid.NewGuid();
        using var cancel = new CancellationTokenSource();
        var opening = rig.OpenScopeAsync(binding, cancellationToken: cancel.Token);
        await entered.Task.WaitAsync(guard);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(guard));
        var processed = await Assert.ThrowsAsync<PoolCallException>(() => rig.HealthAsync(Guid.NewGuid()).WaitAsync(guard));
        processed.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        proceed.Set();

        var late = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(binding).WaitAsync(guard));
        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Types.ScopeCount.Should().Be(0);
        await rig.ReleaseTypeAsync("pool-fixture").WaitAsync(guard);
        rig.Types.ContextCount.Should().Be(0);
    }

    [Fact]
    public async Task An_open_cancelled_after_the_load_leaves_no_context_behind()
    {
        var guard = TimeSpan.FromSeconds(60);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        await using var rig = await PoolRig.StartAsync(
            typeContextCreated: _ =>
            {
                entered.TrySetResult();
                proceed.Wait(guard).Should().BeTrue("the open was released");
            },
            typeContextRetired: (_, _) => retired.TrySetResult());
        using var cancel = new CancellationTokenSource();
        var opening = rig.OpenScopeAsync(Guid.NewGuid(), cancellationToken: cancel.Token);
        await entered.Task.WaitAsync(guard);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(guard));
        var processed = await Assert.ThrowsAsync<PoolCallException>(() => rig.HealthAsync(Guid.NewGuid()).WaitAsync(guard));
        processed.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        proceed.Set();

        await retired.Task.WaitAsync(guard);
        rig.Types.ScopeCount.Should().Be(0);
        rig.Types.ContextCount.Should().Be(0);
    }

    [Fact]
    public async Task A_call_for_a_closed_scope_is_refused_without_running_plugin_code()
    {
        await using var rig = await PoolRig.StartAsync();
        var closed = Guid.NewGuid();
        await rig.OpenScopeAsync(closed);
        (await rig.ProbeAsync(closed)).Count.Should().Be(1);
        await rig.CloseScopeAsync(closed);
        var next = Guid.NewGuid();
        await rig.OpenScopeAsync(next);

        var late = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(closed));

        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await rig.ProbeAsync(next)).Count.Should().Be(2);
    }

    [Fact]
    public async Task A_call_without_a_binding_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        await rig.OpenScopeAsync(Guid.NewGuid());

        var none = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(null));
        var unknown = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(Guid.NewGuid()));

        none.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        unknown.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task Closing_a_scope_waits_for_its_running_calls_then_refuses_its_host_calls()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var services = rig.Types.HostServicesOf(id)!;
        await services.AuditSink.WriteAsync("before", "type");
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");

            var close = rig.CloseScopeAsync(id);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

            close.IsCompleted.Should().BeFalse();
            var late = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(id));
            late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
            parking.Release();
            await Guarded.For(parked, "the parked call to end");
            await Guarded.For(close, "the close to answer");
        }
        finally
        {
            parking.Release();
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => services.AuditSink.WriteAsync("after", "type"));
        rig.Recorded<AuditRequest>().Should().ContainSingle(request => request.Action == "before");
        rig.Types.ScopeCount.Should().Be(0);
    }

    [Fact]
    public async Task A_close_stops_waiting_at_the_close_wait()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var services = rig.Types.HostServicesOf(id)!;
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");
            var close = rig.CloseScopeAsync(id);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

            rig.HostTime.Advance(PoolDeadlines.ScopeCloseWait);
            await Guarded.For(close, "the close to answer after the close wait");

            await Assert.ThrowsAsync<ObjectDisposedException>(() => services.AuditSink.WriteAsync("after", "type"));
            rig.Types.ScopeCount.Should().Be(0);
        }
        finally
        {
            parking.Release();
        }

        await Guarded.For(parked.ContinueWith(_ => { }, TaskScheduler.Default), "the parked call to end");
    }

    [Fact]
    public async Task A_registration_is_activated_once_per_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-a");
        await rig.OpenScopeAsync(second, "sha-b");

        var again = await rig.ProbeAsync(first);
        var sameContext = await rig.ProbeAsync(first);
        var otherContext = await rig.ProbeAsync(second);

        sameContext.ObjectId.Should().Be(again.ObjectId);
        otherContext.ObjectId.Should().NotBe(again.ObjectId);
    }

    [Fact]
    public async Task A_registration_whose_constructor_throws_is_answered_factory_failed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.RefusingAsync(id));

        failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
        failure.Message.Should().Contain("PluginForPool.PoolTypeRefusingRegistration").And.Contain("registration refused");
        (await rig.ProbeAsync(id)).Count.Should().Be(1);
    }

    [Fact]
    public async Task Opening_a_binding_twice_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(id, "sha-2"));

        failure.Code.Should().Be(PluginCallCodes.InstanceExists);
        rig.Types.ContextCount.Should().Be(1);
        rig.Types.ScopeCount.Should().Be(1);
    }

    [Fact]
    public async Task An_assembly_that_cannot_be_loaded_is_refused_and_leaves_no_context_behind()
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(Guid.NewGuid(), "sha-1", assemblyPath: NoAssembly));

        failure.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        rig.Types.ContextCount.Should().Be(0);
        rig.Types.ScopeCount.Should().Be(0);
    }

    private const string BuildDigest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OtherDigest = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private static Task OpenBuildAsync(PoolRig rig, Guid binding, string sha, string typeId = "pool-fixture", string digest = BuildDigest, CancellationToken cancellationToken = default) =>
        rig.OpenScopeAsync(binding, sha, typeId, PoolRig.BuildEntry, filesDigest: digest, cancellationToken: cancellationToken);

    private static string CopyOf(PoolRig rig) => Directory.EnumerateDirectories(rig.PoolFilesPath).Single();

    [Fact]
    public async Task An_open_with_a_digest_loads_the_type_from_the_pools_own_copy()
    {
        var contexts = new List<PluginLoadContext>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: contexts.Add);
        rig.OfferFixtureBuild("pool-fixture", BuildDigest);
        var binding = Guid.NewGuid();

        await Guarded.For(OpenBuildAsync(rig, binding, "sha-1"), "the open to answer");

        (await Guarded.For(rig.ProbeAsync(binding), "the probe to answer")).Count.Should().Be(1);
        contexts.Should().ContainSingle().Which.Assemblies
            .Select(assembly => assembly.Location)
            .Should().Contain(location => location.StartsWith(rig.PoolFilesPath, StringComparison.Ordinal) && location.EndsWith(PoolRig.BuildEntry, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_second_open_of_the_same_entry_hash_fetches_nothing_and_checks_nothing()
    {
        await using var rig = await PoolRig.StartAsync();
        rig.OfferFixtureBuild("pool-fixture", BuildDigest);
        var first = Guid.NewGuid();
        await Guarded.For(OpenBuildAsync(rig, first, "sha-1"), "the first open to answer");
        (await Guarded.For(rig.ProbeAsync(first), "the first probe to answer")).Count.Should().Be(1);
        var lists = rig.Files.ListCalls;
        var reads = rig.Files.ReadCalls;
        await File.AppendAllTextAsync(Path.Combine(CopyOf(rig), "Geralt.dll"), "changed");
        var second = Guid.NewGuid();

        await Guarded.For(OpenBuildAsync(rig, second, "sha-1"), "the second open to answer");

        rig.Files.ListCalls.Should().Be(lists);
        rig.Files.ReadCalls.Should().Be(reads);
        rig.Types.ContextCount.Should().Be(1);
        (await Guarded.For(rig.ProbeAsync(second), "the second probe to answer")).Count.Should().Be(2);
    }

    private static (string Path, byte[] Content)[] FixtureFiles()
    {
        var root = Path.GetDirectoryName(PoolFixtureAssemblies.PathOf("PluginForPool"))!;
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'), Content: File.ReadAllBytes(file)))
            .ToArray();
    }

    private static (string Path, byte[] Content)[] WithDependencyChanged((string Path, byte[] Content)[] files) =>
        files.Select(file => file.Path == "Geralt.dll" ? (file.Path, [.. file.Content, 0]) : file).ToArray();

    private static bool LoadedFrom(PluginLoadContext context, string directory) =>
        context.Assemblies.Select(assembly => assembly.Location).Any(location => location.StartsWith(directory, StringComparison.Ordinal));

    private static string CopyOfLength(PoolRig rig, long dependencyLength) =>
        Directory.EnumerateDirectories(rig.PoolFilesPath).Single(copy => new FileInfo(Path.Combine(copy, "Geralt.dll")).Length == dependencyLength);

    [Fact]
    public async Task A_scope_of_a_second_build_with_the_same_entry_bytes_gets_its_own_context_loaded_from_that_build()
    {
        var contexts = new List<PluginLoadContext>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: contexts.Add);
        var files = FixtureFiles();
        var changed = WithDependencyChanged(files);
        rig.Files.Offer("pool-fixture", BuildDigest, files);
        rig.Files.Offer("pool-fixture", OtherDigest, changed);
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();
        await Guarded.For(OpenBuildAsync(rig, before, "sha-1"), "the open before the update to answer");

        await Guarded.For(OpenBuildAsync(rig, after, "sha-1", digest: OtherDigest), "the open after the update to answer");

        Directory.EnumerateDirectories(rig.PoolFilesPath).Should().HaveCount(2, "the pool fetched the updated build beside the first");
        var oldCopy = CopyOfLength(rig, files.Single(file => file.Path == "Geralt.dll").Content.Length);
        var newCopy = CopyOfLength(rig, changed.Single(file => file.Path == "Geralt.dll").Content.Length);
        contexts.Should().HaveCount(2);
        LoadedFrom(contexts[0], oldCopy).Should().BeTrue();
        LoadedFrom(contexts[1], newCopy).Should().BeTrue();
        LoadedFrom(contexts[1], oldCopy).Should().BeFalse();
        rig.Types.ContextCount.Should().Be(2);
        var first = await Guarded.For(rig.ProbeAsync(before), "the probe before the update to answer");
        var second = await Guarded.For(rig.ProbeAsync(after), "the probe after the update to answer");
        second.ObjectId.Should().NotBe(first.ObjectId);
        second.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_scope_of_the_first_build_opened_again_after_the_second_loads_the_first_build_not_the_second()
    {
        var contexts = new List<PluginLoadContext>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: contexts.Add);
        var files = FixtureFiles();
        var changed = WithDependencyChanged(files);
        rig.Files.Offer("pool-fixture", BuildDigest, files);
        rig.Files.Offer("pool-fixture", OtherDigest, changed);
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();
        var again = Guid.NewGuid();
        await Guarded.For(OpenBuildAsync(rig, before, "sha-1"), "the open before the update to answer");
        await Guarded.For(OpenBuildAsync(rig, after, "sha-1", digest: OtherDigest), "the open after the update to answer");
        await Guarded.For(rig.CloseScopeAsync(before), "the close of the first scope to answer");

        await Guarded.For(OpenBuildAsync(rig, again, "sha-1"), "the open of the first build again to answer");

        var oldCopy = CopyOfLength(rig, files.Single(file => file.Path == "Geralt.dll").Content.Length);
        var newCopy = CopyOfLength(rig, changed.Single(file => file.Path == "Geralt.dll").Content.Length);
        contexts.Should().HaveCount(3);
        LoadedFrom(contexts[2], oldCopy).Should().BeTrue();
        LoadedFrom(contexts[2], newCopy).Should().BeFalse();
        rig.Types.ContextCount.Should().Be(2, "the second build stays loaded while its scope is open");
        var probe = await Guarded.For(rig.ProbeAsync(again), "the probe of the reopened build to answer");
        var second = await Guarded.For(rig.ProbeAsync(after), "the probe of the second build to answer");
        probe.Count.Should().Be(1);
        second.ObjectId.Should().NotBe(probe.ObjectId);
    }

    [Fact]
    public async Task In_a_pool_that_reads_the_backends_path_two_paths_with_the_same_entry_bytes_get_two_contexts()
    {
        var contexts = new List<PluginLoadContext>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: contexts.Add);
        var source = Path.GetDirectoryName(PoolFixtureAssemblies.PathOf("PluginForPool"))!;
        var copy = Path.Combine(Path.GetTempPath(), "reeve-pool-path-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(source, copy);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            await rig.OpenScopeAsync(first, "sha-1");

            await rig.OpenScopeAsync(second, "sha-1", assemblyPath: Path.Combine(copy, PoolRig.BuildEntry));

            contexts.Should().HaveCount(2);
            LoadedFrom(contexts[1], copy).Should().BeTrue();
            rig.Types.ContextCount.Should().Be(2);
            var one = await rig.ProbeAsync(first);
            var two = await rig.ProbeAsync(second);
            two.ObjectId.Should().NotBe(one.ObjectId);
            two.Count.Should().Be(1);
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }

    [Fact]
    public async Task Two_spellings_of_one_path_in_the_default_pool_reuse_one_context()
    {
        var contexts = new List<PluginLoadContext>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: contexts.Add);
        var plain = PoolFixtureAssemblies.PathOf("PluginForPool");
        var directory = Path.GetDirectoryName(plain)!;
        var spelled = Path.Combine(directory, ".", Path.GetFileName(plain));
        var detour = Path.Combine(directory, "..", Path.GetFileName(directory), Path.GetFileName(plain));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-1", assemblyPath: plain);

        await rig.OpenScopeAsync(second, "sha-1", assemblyPath: spelled);
        await rig.OpenScopeAsync(third, "sha-1", assemblyPath: detour);

        contexts.Should().ContainSingle();
        rig.Types.ContextCount.Should().Be(1);
        var one = await rig.ProbeAsync(first);
        var two = await rig.ProbeAsync(second);
        var three = await rig.ProbeAsync(third);
        two.ObjectId.Should().Be(one.ObjectId);
        three.ObjectId.Should().Be(one.ObjectId);
    }

    [Fact]
    public async Task The_same_path_and_entry_opened_again_reuses_its_context()
    {
        var contexts = new List<PluginLoadContext>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: contexts.Add);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-1");

        await rig.OpenScopeAsync(second, "sha-1");

        contexts.Should().ContainSingle();
        rig.Types.ContextCount.Should().Be(1);
        var one = await rig.ProbeAsync(first);
        var two = await rig.ProbeAsync(second);
        two.ObjectId.Should().Be(one.ObjectId);
        two.Count.Should().Be(one.Count + 1);
    }

    private static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    [Fact]
    public async Task An_open_whose_fetch_fails_opens_no_scope_and_leaves_no_context()
    {
        var contexts = 0;
        await using var rig = await PoolRig.StartAsync(typeContextCreated: _ => Interlocked.Increment(ref contexts));
        rig.OfferFixtureBuild("pool-fixture", BuildDigest);
        rig.Files.ReadFailure = new PoolCallException("backend_refused", "the backend refused the read");

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(OpenBuildAsync(rig, Guid.NewGuid(), "sha-1"), "the open to fail"));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        rig.Types.ScopeCount.Should().Be(0);
        rig.Types.ContextCount.Should().Be(0);
        contexts.Should().Be(0);
        rig.Logs.CreatedCategories.Should().NotContain(category => category.Contains(nameof(PoolFacades), StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_open_of_another_type_is_admitted_while_a_fetch_is_held()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await PoolRig.StartAsync();
        rig.OfferFixtureBuild("pool-fixture", BuildDigest);
        rig.OfferFixtureBuild("pool-fixture-bare", OtherDigest);
        rig.Files.BeforeRead = async (request, cancellationToken) =>
        {
            if (request.PluginTypeId == "pool-fixture")
            {
                held.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
        };
        var holding = OpenBuildAsync(rig, Guid.NewGuid(), "sha-1");
        try
        {
            await Guarded.For(held.Task, "the read of the first type to be held");

            await Guarded.For(OpenBuildAsync(rig, Guid.NewGuid(), "sha-bare", "pool-fixture-bare", OtherDigest), "the open of the other type to answer");

            holding.IsCompleted.Should().BeFalse();
            rig.Types.ScopeCount.Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
        }

        await Guarded.For(holding, "the held open to answer");
        rig.Types.ScopeCount.Should().Be(2);
    }

    [Fact]
    public async Task An_open_cancelled_while_its_fetch_runs_opens_no_scope_and_the_fetch_completes_for_the_next_open()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await PoolRig.StartAsync();
        rig.OfferFixtureBuild("pool-fixture", BuildDigest);
        rig.Files.BeforeRead = async (_, cancellationToken) =>
        {
            held.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        using var cancel = new CancellationTokenSource();
        var opening = OpenBuildAsync(rig, Guid.NewGuid(), "sha-1", cancellationToken: cancel.Token);
        try
        {
            await Guarded.For(held.Task, "the read to be held");

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Guarded.For(opening, "the open to be cancelled"));
        }
        finally
        {
            release.TrySetResult();
        }

        rig.Types.ScopeCount.Should().Be(0);
        rig.Types.ContextCount.Should().Be(0);
        var next = Guid.NewGuid();
        await Guarded.For(OpenBuildAsync(rig, next, "sha-1"), "the next open to answer");
        rig.Files.ListCalls.Should().Be(1);
        rig.Types.ScopeCount.Should().Be(1);
    }

    [Fact]
    public async Task An_open_from_a_copy_with_a_changed_file_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        rig.OfferFixtureBuild("pool-fixture", BuildDigest);
        await Guarded.For(OpenBuildAsync(rig, Guid.NewGuid(), "sha-1"), "the first open to answer");
        await File.AppendAllTextAsync(Path.Combine(CopyOf(rig), "Geralt.dll"), "changed");

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(OpenBuildAsync(rig, Guid.NewGuid(), "sha-2"), "the open to be refused"));

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.Message.Should().Contain("Geralt.dll").And.NotContain(rig.PoolFilesPath);
        rig.Types.ScopeCount.Should().Be(1);
        rig.Types.ContextCount.Should().Be(1);
    }

    [Fact]
    public async Task Closing_an_unknown_binding_answers_success()
    {
        await using var rig = await PoolRig.StartAsync();

        await rig.CloseScopeAsync(Guid.NewGuid());
        await rig.ReleaseTypeAsync("unknown-type");
    }

    [Fact]
    public async Task A_scope_opened_while_the_last_scope_of_a_superseded_context_is_closing_keeps_that_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var old = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await rig.OpenScopeAsync(old, "sha-old");
        await rig.OpenScopeAsync(newer, "sha-new");
        (await rig.ProbeAsync(old)).Count.Should().Be(1);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(old);
        var reopened = Guid.NewGuid();
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");
            var close = rig.CloseScopeAsync(old);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

            await rig.OpenScopeAsync(reopened, "sha-old");
            parking.Release();
            await Guarded.For(parked, "the parked call to end");
            await Guarded.For(close, "the close to answer");
        }
        finally
        {
            parking.Release();
        }

        (await rig.ProbeAsync(reopened)).Count.Should().Be(2);
        rig.Types.ContextCount.Should().Be(2);
        await rig.CloseScopeAsync(newer);
        rig.Types.ContextCount.Should().Be(1);
        (await rig.ProbeAsync(reopened)).Count.Should().Be(3);
        await rig.CloseScopeAsync(reopened);
        rig.Types.ContextCount.Should().Be(1);
        var last = Guid.NewGuid();
        await rig.OpenScopeAsync(last, "sha-old");
        (await rig.ProbeAsync(last)).Count.Should().Be(4);
    }

    [Fact]
    public async Task A_type_endpoint_set_finds_the_instances_of_the_session_it_was_registered_with()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        await rig.OpenScopeAsync(binding);

        (await rig.KnowsInstanceAsync(binding, instanceId)).Should().Be("False");
        await rig.CreateAsync(rig.CreateRequest(instanceId));

        (await rig.KnowsInstanceAsync(binding, instanceId)).Should().Be("True");
    }

    [Fact]
    public async Task The_type_s_factory_is_the_same_object_for_every_scope_of_a_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-a");
        await rig.OpenScopeAsync(second, "sha-a");
        await rig.OpenScopeAsync(other, "sha-b");

        var one = await rig.FactoryAsync(first);
        var again = await rig.FactoryAsync(first);
        var sibling = await rig.FactoryAsync(second);
        var otherContext = await rig.FactoryAsync(other);

        again.Should().Be(one);
        sibling.Should().Be(one);
        otherContext.Should().NotBe(one);
    }

    [Fact]
    public async Task A_type_whose_factory_cannot_be_found_is_answered_as_the_instance_path_answers_it()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id, pluginTypeId: "no-such-type");

        var first = await Assert.ThrowsAsync<PoolCallException>(() => rig.FactoryAsync(id));
        var second = await Assert.ThrowsAsync<PoolCallException>(() => rig.FactoryAsync(id));

        first.Code.Should().Be(PluginCallCodes.TypeNotFound);
        second.Code.Should().Be(PluginCallCodes.TypeNotFound);
        first.Message.Should().Contain("no-such-type").And.Contain("pool-fixture");
    }

    [Fact]
    public async Task A_context_stays_loaded_until_the_last_call_ends_though_its_scope_was_closed_at_the_wait()
    {
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await PoolRig.StartAsync(typeContextRetired: (_, sha) =>
        {
            if (sha == "sha-old")
            {
                retired.TrySetResult();
            }
        });
        var old = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await rig.OpenScopeAsync(old, "sha-old");
        await rig.OpenScopeAsync(newer, "sha-new");
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(old);
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");
            var close = rig.CloseScopeAsync(old);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

            rig.HostTime.Advance(PoolDeadlines.ScopeCloseWait);
            await Guarded.For(close, "the close to answer at the close wait");

            rig.Types.ScopeCount.Should().Be(1);
            rig.Types.ContextCount.Should().Be(2);
            retired.Task.IsCompleted.Should().BeFalse();
            parking.Release();
            await Guarded.For(parked, "the parked call to end");
            await Guarded.For(retired.Task, "the context to be retired once its last call ended");
        }
        finally
        {
            parking.Release();
        }

        rig.Types.ContextCount.Should().Be(1);
    }

    [Fact]
    public async Task Session_end_waits_for_running_calls_at_most_the_shutdown_budget_and_retires_every_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");
            var ending = rig.Types.CloseAllAsync(rig.SessionEnd());
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget), "the session end to wait for the running call");

            ending.IsCompleted.Should().BeFalse();
            rig.HostTime.Advance(PoolInstanceHost.ShutdownBudget);
            await Guarded.For(ending, "the session end to stop waiting at the shutdown budget");

            rig.Types.ContextCount.Should().Be(0);
        }
        finally
        {
            parking.Release();
        }

        await Guarded.For(parked, "the parked call to end");
    }

    [Fact]
    public async Task Disposing_the_host_after_the_session_end_ran_out_of_budget_does_not_log_the_budget_again()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var ownedDispose = rig.TypeProbe.OwnDispose = new PoolRig.Hold();
        await rig.OwnAsync(id, "gated");
        try
        {
            var ending = rig.Types.CloseAllAsync(rig.SessionEnd());
            await Guarded.For(ownedDispose.Entered, "the session end to reach the owned object");
            rig.HostTime.Advance(PoolInstanceHost.ShutdownBudget);
            await Guarded.For(ending, "the session end to stop waiting at the shutdown budget");

            await Guarded.For(rig.Types.DisposeAsync().AsTask(), "the disposal to return on the spent clock");

            rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("scopes did not end within", StringComparison.Ordinal))
                .Should().Be(1);
        }
        finally
        {
            ownedDispose.Release();
        }
    }

    [Fact]
    public async Task An_open_is_refused_previous_copy_running_while_the_close_of_that_binding_runs()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");
            var close = rig.CloseScopeAsync(id);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

            var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(id));

            failure.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
            parking.Release();
            await Guarded.For(parked, "the parked call to end");
            await Guarded.For(close, "the close to answer");
        }
        finally
        {
            parking.Release();
        }

        await rig.OpenScopeAsync(id);
    }

    [Fact]
    public async Task A_type_whose_registration_fails_when_the_factory_is_read_is_answered_factory_failed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id, pluginTypeId: "anything", assemblyPath: PoolFixtureAssemblies.PathOf("PluginWithThrowingFactory"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.FactoryAsync(id));

        failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
        failure.Message.Should().Contain("Fixture: reading this factory's id throws.");
    }

    [Fact]
    public async Task A_registration_that_failed_is_constructed_again_by_the_next_read()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        using var probe = new ProbeFile();
        var mark = probe.Path + ".failed";
        Environment.SetEnvironmentVariable("POOL_TYPE_FLAKY_MARK", mark);
        try
        {
            var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.FlakyRegistrationAsync(id));
            var again = await rig.FlakyRegistrationAsync(id);
            var cached = await rig.FlakyRegistrationAsync(id);

            failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
            failure.Message.Should().Contain("first construction fails");
            again.Should().Be("1");
            cached.Should().Be("1");
        }
        finally
        {
            Environment.SetEnvironmentVariable("POOL_TYPE_FLAKY_MARK", null);
        }
    }

    [Fact]
    public async Task A_registration_whose_constructor_parks_blocks_no_other_read_and_is_constructed_once_for_every_reader()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        using var probe = new ProbeFile();
        var go = probe.Path + ".go";
        Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", probe.Path);
        try
        {
            var first = rig.ParkingRegistrationAsync(id);
            await probe.WaitForLineAsync("constructing");

            (await Guarded.For(rig.ProbeAsync(id), "a read of another key while a constructor parks")).Count.Should().Be(1);
            using var giveUp = new CancellationTokenSource();
            var second = rig.ParkingRegistrationAsync(id, giveUp.Token);
            await Guarded.For(rig.TypeProbe.ParkingReadsStarted.WaitAsync(), "the first reader to start in the pool");
            await Guarded.For(rig.TypeProbe.ParkingReadsStarted.WaitAsync(), "the second reader to start in the pool");
            await giveUp.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            await Guarded.For(rig.TypeProbe.ParkingReadEnded.Task, "the pool to end the call of the reader that gave up");
            await File.WriteAllTextAsync(go, "go");

            (await Guarded.For(first, "the first reader to see the construction")).Should().Be("1");
            (await Guarded.For(rig.ParkingRegistrationAsync(id), "a later reader to see the construction")).Should().Be("1");
            probe.Lines().Count(line => line == "constructing").Should().Be(1);
        }
        finally
        {
            Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", null);
            await File.WriteAllTextAsync(go, "go");
        }
    }

    [Fact]
    public async Task A_context_stays_loaded_until_a_construction_that_outlived_its_reader_ends()
    {
        var created = new List<WeakReference>();
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await PoolRig.StartAsync(
            typeContextCreated: context => created.Add(new WeakReference(context)),
            typeContextRetired: (_, sha) =>
            {
                if (sha == "sha-old")
                {
                    retired.TrySetResult();
                }
            });
        var old = Guid.NewGuid();
        await rig.OpenScopeAsync(old, "sha-old");
        await rig.OpenScopeAsync(Guid.NewGuid(), "sha-new");
        using var probe = new ProbeFile();
        var go = probe.Path + ".go";
        Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", probe.Path);
        try
        {
            using var giveUp = new CancellationTokenSource();
            var reading = rig.ParkingRegistrationAsync(old, giveUp.Token);
            await probe.WaitForLineAsync("constructing");
            await giveUp.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            await Guarded.For(rig.TypeProbe.ParkingReadEnded.Task, "the pool to end the call of the reader that gave up");

            await Guarded.For(rig.CloseScopeAsync(old), "the close of the scope whose reader gave up");

            rig.Types.ContextCount.Should().Be(2);
            retired.Task.IsCompleted.Should().BeFalse();
            StaysAliveThroughCollections(created[0]).Should().BeTrue("the constructor still runs in the context");
            await File.WriteAllTextAsync(go, "go");
            await Guarded.For(retired.Task, "the context to be retired once its construction ended");
        }
        finally
        {
            Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", null);
            await File.WriteAllTextAsync(go, "go");
        }

        rig.Types.ContextCount.Should().Be(1);
        await Unloaded.WaitAsync(created[0], "the context whose construction ended");
    }

    [Fact]
    public async Task Session_end_retires_a_context_whose_construction_still_runs_after_the_shutdown_budget()
    {
        var retirements = 0;
        await using var rig = await PoolRig.StartAsync(typeContextRetired: (_, _) => Interlocked.Increment(ref retirements));
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        using var probe = new ProbeFile();
        var go = probe.Path + ".go";
        Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", probe.Path);
        try
        {
            var reading = rig.ParkingRegistrationAsync(id);
            await probe.WaitForLineAsync("constructing");
            await rig.ReleaseTypeAsync("pool-fixture");
            var ending = rig.Types.CloseAllAsync(rig.SessionEnd());
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget), "the session end to wait for the running call");

            rig.HostTime.Advance(PoolInstanceHost.ShutdownBudget);
            await Guarded.For(ending, "the session end to stop waiting at the shutdown budget");

            rig.Types.ContextCount.Should().Be(0);
            Volatile.Read(ref retirements).Should().Be(1);
            await File.WriteAllTextAsync(go, "go");
            await Guarded.For(reading, "the reading call to end");
            await Guarded.For(rig.Types.CloseAllAsync(rig.SessionEnd()), "the second session end");
            Volatile.Read(ref retirements).Should().Be(1);
        }
        finally
        {
            Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", null);
            await File.WriteAllTextAsync(go, "go");
        }
    }

    [Fact]
    public async Task Owning_on_a_closed_scope_disposes_the_object_before_it_refuses_and_keeps_the_context_loaded_meanwhile()
    {
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retirements = 0;
        await using var rig = await PoolRig.StartAsync(typeContextRetired: (_, _) =>
        {
            Interlocked.Increment(ref retirements);
            retired.TrySetResult();
        });
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var disposing = rig.TypeProbe.OwnDispose = new PoolRig.Hold();
        var owning = rig.OwnLateAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the handler to start");
            var close = rig.CloseScopeAsync(id);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");
            rig.HostTime.Advance(PoolDeadlines.ScopeCloseWait);
            await Guarded.For(close, "the close to answer after the close wait");

            parking.Release();
            await Guarded.For(disposing.Entered, "the dispose of the late object to start");
            await rig.ReleaseTypeAsync("pool-fixture");

            rig.Types.ContextCount.Should().Be(1);
            Volatile.Read(ref retirements).Should().Be(0);
            disposing.Release();
            (await Guarded.For(owning, "the handler to be refused")).Text.Should().Be("refused");
            await Guarded.For(retired.Task, "the context to be retired");
            rig.Types.ContextCount.Should().Be(0);
            Volatile.Read(ref retirements).Should().Be(1);
        }
        finally
        {
            parking.Release();
            disposing.Release();
        }
    }

    [Fact]
    public async Task A_construction_is_refused_in_a_context_that_session_end_retired()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        using var probe = new ProbeFile();
        var go = probe.Path + ".go";
        Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", probe.Path);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var reading = rig.ParkedRegistrationAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the call to start");
            var ending = rig.Types.CloseAllAsync(rig.SessionEnd());
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget), "the session end to wait for the running call");
            rig.HostTime.Advance(PoolInstanceHost.ShutdownBudget);
            await Guarded.For(ending, "the session end to stop waiting at the shutdown budget");
            rig.Types.ContextCount.Should().Be(0);

            parking.Release();
            var refusal = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(reading, "the late reader to be refused"));

            refusal.Code.Should().Be(PluginCallCodes.InstanceUnknown);
            probe.Lines().Should().BeEmpty();
        }
        finally
        {
            Environment.SetEnvironmentVariable("POOL_TYPE_PARKING_PROBE", null);
            parking.Release();
            await File.WriteAllTextAsync(go, "go");
        }
    }

    [Fact]
    public async Task A_handler_failure_is_mapped_by_fault_of_and_a_refusal_before_the_handler_is_not()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);

        var mapped = await Assert.ThrowsAsync<PoolCallException>(() => rig.FaultAsync(id));
        rig.TypeProbe.FaultMappings.Should().Be(1);
        var unknown = await Assert.ThrowsAsync<PoolCallException>(() => rig.FaultAsync(Guid.NewGuid()));
        var unbound = await Assert.ThrowsAsync<PoolCallException>(() => rig.FaultAsync(null));

        mapped.Code.Should().Be("mapped_code");
        mapped.Message.Should().Be("mapped boom");
        unknown.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        unbound.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.TypeProbe.FaultMappings.Should().Be(1);
    }

    [Fact]
    public async Task Closing_a_scope_disposes_what_it_owns_in_reverse_order_before_its_host_services()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        await rig.OwnAsync(id, "host-first");
        await rig.OwnAsync(id, "throw-second");
        await rig.OwnAsync(id, "third");

        await rig.CloseScopeAsync(id);

        rig.TypeProbe.Disposed.Should().Equal("third", "throw-second", "host-first");
        rig.Recorded<AuditRequest>().Should().ContainSingle(request => request.Action == "owned-host-first");
        rig.Types.ScopeCount.Should().Be(0);
    }

    [Fact]
    public async Task Session_end_starts_the_stop_of_the_instances_although_a_trigger_s_stop_blocks()
    {
        using var triggerProbe = new ProbeFile();
        var gate = TriggerRig.GateIn(triggerProbe, "stop.gate");
        await using var rig = await PoolRig.StartAsync();
        var instanceProbe = rig.NewProbe();
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, instanceProbe));
        await rig.StartInstanceAsync(instance);
        var binding = await rig.OpenTriggerScopeAsync();
        await rig.ArmAsync(binding, TriggerRig.Arm(TriggerRig.Firing, ("probe", triggerProbe.Path), ("stop", $"block:{gate}")));
        try
        {
            var sessionEnd = rig.SessionEnd();
            var ending = Task.Run(async () =>
            {
                await rig.Types.CloseAllAsync(sessionEnd);
                await rig.Host.StopAllAsync(sessionEnd);
            });
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget), "the session end to wait for the blocked stop");
            rig.HostTime.Advance(PoolInstanceHost.ShutdownBudget);
            await Guarded.For(ending, "the session end to go on to the instances");
            await Guarded.For(instanceProbe.WaitForLineAsync("stopped"), "the instance to be stopped");
            await Guarded.For(instanceProbe.WaitForLineAsync("disposed"), "the instance to be disposed");

            rig.Types.ContextCount.Should().Be(0);
        }
        finally
        {
            TriggerRig.Release(gate);
        }
    }

    [Fact]
    public async Task Session_end_closes_every_scope_and_retires_every_context()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-a");
        await rig.OpenScopeAsync(second, "sha-b");
        var services = rig.Types.HostServicesOf(first)!;

        await Guarded.For(rig.Types.CloseAllAsync(rig.SessionEnd()), "the pool to close every scope");

        rig.Types.ScopeCount.Should().Be(0);
        rig.Types.ContextCount.Should().Be(0);
        created.Should().HaveCount(2);
        foreach (var context in created)
        {
            await Unloaded.WaitAsync(context, "a context retired by the session end");
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => services.AuditSink.WriteAsync("after", "type"));
        var late = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(second));
        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(Guid.NewGuid()));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool StaysAliveThroughCollections(WeakReference context)
    {
        for (var round = 0; round < 20; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return context.IsAlive;
    }

    [Fact]
    public async Task A_scope_close_waits_one_budget_for_calls_owned_objects_and_host_services()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var ownedDispose = rig.TypeProbe.OwnDispose = new PoolRig.Hold();
        await rig.OwnAsync(id, "gated");
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");
            var close = rig.CloseScopeAsync(id);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

            rig.HostTime.Advance(PoolDeadlines.ScopeCloseWait);
            await Guarded.For(ownedDispose.Entered, "the close to reach the owned object");
            close.IsCompleted.Should().BeFalse();
            rig.HostTime.Advance(PoolDeadlines.Teardown - PoolDeadlines.ScopeCloseWait - TimeSpan.FromSeconds(1));
            close.IsCompleted.Should().BeFalse("the owned object and the call share one budget");
            rig.HostTime.Advance(TimeSpan.FromSeconds(1));
            var failure = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(close, "the close to answer at the budget"));

            failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        }
        finally
        {
            ownedDispose.Release();
            parking.Release();
        }

        await Guarded.For(parked.ContinueWith(_ => { }, TaskScheduler.Default), "the parked call to end");
    }

    [Fact]
    public async Task An_owned_object_that_never_disposes_does_not_hold_the_close_beyond_the_budget()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var ownedDispose = rig.TypeProbe.OwnDispose = new PoolRig.Hold();
        await rig.OwnAsync(id, "gated");
        try
        {
            var close = rig.CloseScopeAsync(id);
            await Guarded.For(ownedDispose.Entered, "the close to reach the owned object");

            rig.HostTime.Advance(PoolDeadlines.Teardown);
            var failure = await Assert.ThrowsAsync<PoolCallException>(() => Guarded.For(close, "the close to answer at the budget"));
            var reopened = await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(id));
            ownedDispose.Release();
            await Guarded.For(rig.CloseScopeAsync(id), "the close to end once the owned object disposed");

            failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
            failure.Message.Should().Be($"The teardown of the binding {id:N} did not end within 25 s at an object owned by the scope; it continues in the pool.");
            reopened.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
            rig.Types.ScopeCount.Should().Be(0);
        }
        finally
        {
            ownedDispose.Release();
        }
    }
}

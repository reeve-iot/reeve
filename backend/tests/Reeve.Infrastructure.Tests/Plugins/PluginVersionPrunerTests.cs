using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Plugins;

[Collection(ProcessGcStateCollection.Name)]
public sealed class PluginVersionPrunerTests : IDisposable
{
    private const string Type = "acme-agent";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pruner-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _repository = Guid.NewGuid();
    private readonly FakePluginInstallationRecords _records = new();
    private readonly IActivePluginUpdates _updates = Substitute.For<IActivePluginUpdates>();
    private readonly PluginInstallInFlight _gate = new();
    private readonly LevelLog<PluginVersionPruner> _log = new();

    public PluginVersionPrunerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _parts.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string Dir(string version, Guid? repository = null, string? root = null) =>
        Path.Combine(root ?? _root, (repository ?? _repository).ToString("D"), version);

    private void Install(string version, string pluginTypeId = Type, Guid? repository = null, string? root = null)
    {
        var dir = Dir(version, repository, root);
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{pluginTypeId}}","dllAssetName":"Reeve.Plugins.Acme.dll","version":"{{version}}"}""");
    }

    private string[] OnDisk(string? root = null) =>
        Directory.GetDirectories(Path.Combine(root ?? _root, _repository.ToString("D"))).Select(Path.GetFileName).Order().ToArray()!;

    private readonly IPluginInstanceManager _instances = Substitute.For<IPluginInstanceManager>();
    private readonly PooledPartsRig _parts = new();

    private PluginVersionPruner NewPruner(IPluginInstallGate? gate = null, int waitSeconds = 0, string? root = null)
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var scopes = new PooledScopes(
            InertTypeVerification.Instance, PooledFactories.Hashes, replicas, new PoolCalls(() => replicas), new PooledBindings(),
            PooledEgressParts.WithoutGates, Options.Create(new PluginsOptions()), NullLogger<PooledScopes>.Instance);
        var inUse = new PluginDirectoriesInUse(_instances, PooledFactories.EmptyRegistry(TimeProvider.System), _parts.Registrar(), scopes);
        var services = new ServiceCollection().AddScoped(_ => _updates).BuildServiceProvider();
        return new PluginVersionPruner(
            services.GetRequiredService<IServiceScopeFactory>(), _records,
            Options.Create(new PluginsOptions { CustomPluginsDirectory = root ?? _root, RetentionLockWaitSeconds = waitSeconds }),
            gate ?? _gate, inUse, _log);
    }

    private Task Prune(string target, string? replaced) => NewPruner().PruneAsync(_repository, Type, target, replaced, default);

    private void OwnersExample(string? root = null)
    {
        foreach (var version in new[] { "1.0.0", "1.1.0", "1.2.0", "1.3.0" })
        {
            Install(version, root: root);
        }

        _records.Add(Type, "1.3.0", _repository);
    }

    [Fact]
    public async Task Owners_example_removes_only_the_version_before_the_one_before()
    {
        OwnersExample();

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().Equal("1.1.0", "1.2.0", "1.3.0");
    }

    [Fact]
    public async Task A_stale_history_is_cut_to_three_in_one_pass()
    {
        foreach (var version in new[] { "2.49.0", "7.8.0", "7.9.0", "7.10.0", "7.11.0" })
        {
            Install(version);
        }

        _records.Add(Type, "7.11.0", _repository);

        await Prune("7.11.0", "7.10.0");

        OnDisk().Should().Equal("7.10.0", "7.11.0", "7.9.0");
    }

    [Fact]
    public async Task A_downgrade_keeps_the_target_and_the_replaced_version()
    {
        OwnersExample();
        _records.Clear();
        _records.Add(Type, "1.1.0", _repository);

        await Prune("1.1.0", "1.3.0");

        OnDisk().Should().Equal("1.1.0", "1.2.0", "1.3.0");
    }

    [Fact]
    public async Task A_first_install_deletes_nothing()
    {
        Install("1.0.0");
        _records.Add(Type, "1.0.0", _repository);

        await Prune("1.0.0", null);

        OnDisk().Should().Equal("1.0.0");
    }

    [Fact]
    public async Task Fewer_than_three_versions_delete_nothing()
    {
        Install("1.2.0");
        Install("1.3.0");
        _records.Add(Type, "1.3.0", _repository);

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().Equal("1.2.0", "1.3.0");
    }

    [Fact]
    public async Task An_unreadable_record_deletes_nothing()
    {
        OwnersExample();
        _records.Fault = () => new InvalidOperationException("database unavailable");

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().HaveCount(4);
    }

    [Theory]
    [InlineData("no record")]
    [InlineData("the record names another version")]
    public async Task A_record_that_does_not_name_the_target_deletes_nothing(string why)
    {
        OwnersExample();
        _records.Clear();
        if (why != "no record")
        {
            _records.Add(Type, "1.2.0", _repository);
        }

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().HaveCount(4);
    }

    [Fact]
    public async Task An_update_to_another_version_in_flight_deletes_nothing()
    {
        OwnersExample();
        _updates.ForTypeAsync(Type, Arg.Any<CancellationToken>())
            .Returns(new ActivePluginUpdate(Guid.NewGuid(), "1.4.0", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)));

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().HaveCount(4);
    }

    [Fact]
    public async Task The_update_that_is_being_rolled_to_the_target_does_not_stop_the_prune()
    {
        OwnersExample();
        _updates.ForTypeAsync(Type, Arg.Any<CancellationToken>())
            .Returns(new ActivePluginUpdate(Guid.NewGuid(), "1.3.0", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)));

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().Equal("1.1.0", "1.2.0", "1.3.0");
    }

    [Fact]
    public async Task An_unreadable_update_state_deletes_nothing()
    {
        OwnersExample();
        _updates.ForTypeAsync(Type, Arg.Any<CancellationToken>())
            .Returns<ActivePluginUpdate?>(_ => throw new InvalidOperationException("database unavailable"));

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().HaveCount(4);
    }

    [Fact]
    public async Task An_install_in_flight_here_deletes_nothing()
    {
        OwnersExample();
        using var install = await _gate.EnterAsync(Type, default);

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().HaveCount(4);
        _log.Entries.Should().Contain(e => e.Level == LogLevel.Warning, "a pass that was blocked reports it");
    }

    [Fact]
    public async Task A_target_that_is_not_on_this_replicas_disk_deletes_nothing()
    {
        Install("1.0.0");
        Install("1.1.0");
        Install("1.2.0");
        _records.Add(Type, "1.3.0", _repository);

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().Equal("1.0.0", "1.1.0", "1.2.0");
    }

    [Fact]
    public async Task Other_types_other_repositories_and_manifestless_directories_are_left_alone()
    {
        OwnersExample();
        var otherRepository = Guid.NewGuid();
        Install("1.0.0", repository: otherRepository);
        Install("0.5.0", pluginTypeId: "other-agent");
        Directory.CreateDirectory(Dir("scratch"));

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().Equal("0.5.0", "1.1.0", "1.2.0", "1.3.0", "scratch");
        Directory.Exists(Dir("1.0.0", otherRepository)).Should().BeTrue();
    }

    private string RealAssemblyIn(string version)
    {
        var dll = Path.Combine(Dir(version), "Reeve.Plugins.Acme.dll");
        File.Copy(typeof(PluginVersionPrunerTests).Assembly.Location, dll);
        return dll;
    }

    [Fact]
    public async Task The_pruner_keeps_a_superseded_version_a_pooled_instance_runs_from()
    {
        OwnersExample();
        _instances.GetLoadedAssemblyPaths().Returns([Path.Combine(Dir("1.0.0"), "Reeve.Plugins.Acme.dll")]);

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().Equal("1.0.0", "1.1.0", "1.2.0", "1.3.0");
        _log.Entries.Should().Contain(e => e.Level == LogLevel.Information && e.Message.Contains("a running plugin, an open scope or a registered type still uses it"));
    }

    [Fact]
    public async Task A_build_loaded_from_below_a_version_directory_keeps_that_version_directory()
    {
        OwnersExample();
        var buildDirectory = Path.Combine(Dir("1.0.0"), "net10.0");
        Directory.CreateDirectory(buildDirectory);
        var dll = Path.Combine(buildDirectory, "Reeve.Plugins.Acme.dll");
        File.Copy(typeof(PluginVersionPrunerTests).Assembly.Location, dll);
        var live = new PluginLoadContext(dll);
        try
        {
            await NewPruner().PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

            OnDisk().Should().Equal("1.0.0", "1.1.0", "1.2.0", "1.3.0");
        }
        finally
        {
            GC.KeepAlive(live);
            live.Unload();
        }
    }

    [Fact]
    public void A_sibling_directory_with_a_common_name_prefix_is_not_in_use()
    {
        PluginVersionPruner.IsInUse("/root/repo/1.0.0", new HashSet<string> { "/root/repo/1.0.01/net10.0" }).Should().BeFalse();
        PluginVersionPruner.IsInUse("/root/repo/1.0.0", new HashSet<string> { "/root/repo/1.0.0/net10.0" }).Should().BeTrue();
        PluginVersionPruner.IsInUse("/root/repo/1.0.0", new HashSet<string> { "/root/repo/1.0.0" }).Should().BeTrue();
    }

    [Fact]
    public async Task A_directory_a_live_load_context_loaded_from_is_never_deleted()
    {
        OwnersExample();
        var live = new PluginLoadContext(RealAssemblyIn("1.0.0"));
        try
        {
            await NewPruner().PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

            OnDisk().Should().Equal("1.0.0", "1.1.0", "1.2.0", "1.3.0");
        }
        finally
        {
            GC.KeepAlive(live);
            live.Unload();
        }
    }

    [Fact]
    public async Task A_context_that_was_asked_to_unload_but_is_still_reachable_keeps_its_directory()
    {
        OwnersExample();
        var stuck = new PluginLoadContext(RealAssemblyIn("1.0.0"));
        stuck.LoadFromAssemblyPath(Path.Combine(Dir("1.0.0"), "Reeve.Plugins.Acme.dll"));
        stuck.Unload();
        try
        {
            await NewPruner().PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

            Directory.Exists(Dir("1.0.0")).Should().BeTrue("Unload() takes a context out of AssemblyLoadContext.All long before its code is gone");
        }
        finally
        {
            GC.KeepAlive(stuck);
        }
    }

    [Fact]
    public async Task A_context_whose_constructor_threw_does_not_stop_the_prune()
    {
        OwnersExample();
        Record.Exception(() => new PluginLoadContext(Path.Combine(_root, "missing", "Nope.dll"))).Should().NotBeNull();

        await NewPruner().PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

        OnDisk().Should().Equal("1.1.0", "1.2.0", "1.3.0");
    }

    [Fact]
    public async Task A_record_in_another_repository_deletes_nothing_in_this_one()
    {
        var other = Guid.NewGuid();
        OwnersExample();
        foreach (var version in new[] { "1.0.0", "1.1.0", "1.2.0", "1.3.0" })
        {
            Install(version, repository: other);
        }

        _records.Clear();
        _records.Add(Type, "1.3.0", other);

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().HaveCount(4);
        Directory.GetDirectories(Path.Combine(_root, other.ToString("D"))).Should().HaveCount(4);
    }

    [Fact]
    public async Task A_padded_stored_type_id_still_counts_as_the_record()
    {
        OwnersExample();
        _records.Clear();
        var padded = _records.AddStoredAs(Type + " ", "1.3.0");
        typeof(Reeve.Domain.Entities.PluginInstallation).GetProperty(nameof(Reeve.Domain.Entities.PluginInstallation.RepositoryId))!
            .SetValue(padded, _repository);

        await Prune("1.3.0", "1.2.0");

        OnDisk().Should().Equal("1.1.0", "1.2.0", "1.3.0");
    }

    private sealed class StagesAnUpdateInTheGate(IActivePluginUpdates updates, Action write) : IPluginInstallGate
    {
        public ValueTask<IDisposable> EnterAsync(string t, CancellationToken c) => throw new NotSupportedException();

        public ValueTask<IDisposable?> TryEnterSweepAsync(string t, CancellationToken c)
        {
            write();
            updates.ForTypeAsync(t, Arg.Any<CancellationToken>())
                .Returns(new ActivePluginUpdate(Guid.NewGuid(), "1.4.0", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)));
            return ValueTask.FromResult<IDisposable?>(new Noop());
        }

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task An_update_staged_before_the_gate_answers_keeps_its_target()
    {
        OwnersExample();
        var gate = new StagesAnUpdateInTheGate(_updates, () => Install("1.4.0"));

        await NewPruner(gate).PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

        Directory.Exists(Dir("1.4.0")).Should().BeTrue();
    }

    [Fact]
    public async Task An_install_in_flight_here_is_waited_for_not_given_up_on()
    {
        OwnersExample();
        var install = await _gate.EnterAsync(Type, default);
        var pass = NewPruner(waitSeconds: 5).PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

        pass.IsCompleted.Should().BeFalse();
        install.Dispose();
        await pass;

        OnDisk().Should().Equal("1.1.0", "1.2.0", "1.3.0");
    }

    [Fact]
    public async Task A_record_moved_by_the_install_the_pass_waited_for_deletes_nothing()
    {
        OwnersExample();
        Install("1.4.0");
        var install = await _gate.EnterAsync(Type, default);
        var pass = NewPruner(waitSeconds: 5).PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

        _records.Clear();
        _records.Add(Type, "1.4.0", _repository);
        install.Dispose();
        await pass;

        OnDisk().Should().HaveCount(5, "the record is read only once the gate is held");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BuildAndUnload(string assemblyPath)
    {
        var context = new PluginLoadContext(assemblyPath);
        context.LoadFromAssemblyPath(assemblyPath);
        context.Unload();
    }

    [Fact]
    public async Task A_context_that_has_been_collected_no_longer_protects_its_directory()
    {
        OwnersExample();
        var dll = RealAssemblyIn("1.0.0");
        BuildAndUnload(dll);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(dll))!);
        for (var round = 0; round < 10 && PluginLoadContext.LoadedDirectories().Contains(directory); round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        PluginLoadContext.LoadedDirectories().Should().NotContain(directory, "the precondition: the context was collected");
        await NewPruner().PruneAsync(_repository, Type, "1.3.0", "1.2.0", default);

        OnDisk().Should().Equal("1.1.0", "1.2.0", "1.3.0");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BuildAndAbandon(string assemblyPath) =>
        new PluginLoadContext(assemblyPath).LoadFromAssemblyPath(assemblyPath);

    [Fact]
    public void A_context_that_the_finalizer_unloads_still_protects_its_directory_until_it_is_gone()
    {
        OwnersExample();
        var dll = RealAssemblyIn("1.0.0");
        BuildAndAbandon(dll);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(dll))!);

        GC.Collect();
        GC.WaitForPendingFinalizers();

        PluginLoadContext.LoadedDirectories().Should().Contain(directory, "the finalizer's unload keeps the context alive while its code runs");
    }
}

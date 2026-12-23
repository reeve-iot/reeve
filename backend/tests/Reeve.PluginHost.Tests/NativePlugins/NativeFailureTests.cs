using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class NativeFailureTests
{
    private const string Fatal = "plugin.input.command";

    private static readonly string Created = NativeRig.Json(new CreateInstanceResponse(new InstanceCapabilities([], new InstanceFacts(null, null, null, null))), PoolPluginJson.Default.CreateInstanceResponse);

    [Fact]
    public async Task Every_instance_of_a_process_that_dies_ends_with_the_reason()
    {
        await using var rig = new NativeRig();
        var (instances, _) = Hosts(rig);
        var digest = rig.Offer((LifecycleTargets.Create, Created), (Fatal, "exit"));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await instances.CreateAsync(Creation(first, digest), Token);
        await instances.CreateAsync(Creation(second, digest), Token);
        Task<Fault>[] ends = [instances.EndOf(first)!, instances.EndOf(second)!];

        await CallFatalAsync(instances, first);

        var faults = await Task.WhenAll(ends).WaitAsync(NativeRig.HangGuard);
        faults.Should().AllSatisfy(static fault =>
        {
            fault.Code.Should().Be(InstanceFaults.ProcessEnded);
            fault.Message.Should().Be("The plugin's process ended with exit code 3. Its last errors:\nthis is the end");
        });
    }

    [Fact]
    public async Task An_instance_can_be_created_again_after_its_process_has_died()
    {
        await using var rig = new NativeRig();
        var (instances, _) = Hosts(rig);
        var digest = rig.Offer((LifecycleTargets.Create, Created), (Fatal, "exit"));
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, digest), Token);
        var end = instances.EndOf(instanceId)!;
        await CallFatalAsync(instances, instanceId);
        await end.WaitAsync(NativeRig.HangGuard);

        await instances.CreateAsync(Creation(instanceId, digest), Token);

        instances.EndOf(instanceId)!.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_scope_ends_with_its_process()
    {
        await using var rig = new NativeRig();
        var (_, scopes) = Hosts(rig);
        var binding = Guid.NewGuid();
        await scopes.OpenAsync(Opening(binding, rig.Offer((Fatal, "exit"))), describe: false, Token);
        var ended = new TaskCompletionSource();
        await using var registration = scopes.EndedOf(binding).Register(ended.SetResult);

        await scopes.Find(new PoolRequestContext(Fatal, Meta(PoolRequestMeta.Binding, binding)))!.Awaiting(use => use.ForwardAsync(Context(binding), default, Token)).Should().ThrowAsync<PoolCallException>();

        await ended.Task.WaitAsync(NativeRig.HangGuard);
    }

    [Fact]
    public async Task A_process_that_is_no_longer_needed_reports_no_end()
    {
        await using var rig = new NativeRig();
        var (instances, scopes) = Hosts(rig);
        var digest = rig.Offer((LifecycleTargets.Create, Created));
        var (instanceId, binding) = (Guid.NewGuid(), Guid.NewGuid());
        await instances.CreateAsync(Creation(instanceId, digest), Token);
        await scopes.OpenAsync(Opening(binding, digest), describe: false, Token);
        var plugin = PluginOf(instances, instanceId);
        var (end, scopeEnd) = (instances.EndOf(instanceId)!, scopes.EndedOf(binding));

        await instances.DisposeAsync(instanceId, Token);
        await scopes.CloseAsync(binding, Token);
        rig.Time.Advance(NativePluginHost.IdleTime);

        await plugin.Ended.WaitAsync(NativeRig.HangGuard);
        end.IsCompleted.Should().BeFalse();
        scopeEnd.IsCancellationRequested.Should().BeFalse();
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("stopped")]
    public async Task A_process_that_does_not_answer_a_disposal_ends_with_all_its_instances(string does)
    {
        await using var rig = new NativeRig();
        var (instances, _) = Hosts(rig);
        var digest = rig.Offer((LifecycleTargets.Create, Created), (LifecycleTargets.Dispose, does));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await instances.CreateAsync(Creation(first, digest), Token);
        await instances.CreateAsync(Creation(second, digest), Token);
        var end = instances.EndOf(second)!;

        await rig.PassTimeUntilAsync(instances.DisposeAsync(first, Token));
        await rig.PassTimeUntilAsync(end);

        (await end).Message.Should().Be($"The plugin's process did not answer {LifecycleTargets.Dispose} in time and was ended. The plugin's process was ended by the signal SIGKILL.");
        await instances.CreateAsync(Creation(first, digest), Token);
    }

    [Fact]
    public async Task An_instance_whose_creation_blocks_for_good_can_be_created_again()
    {
        await using var rig = new NativeRig();
        var (instances, _) = Hosts(rig);
        var digest = rig.Offer((LifecycleTargets.Create, "hang"));
        var instanceId = Guid.NewGuid();
        using var budget = new CancellationTokenSource();
        var creation = instances.CreateAsync(Creation(instanceId, digest), budget.Token);
        await rig.Logs.WaitForAsync(static entry => entry.Message == "sonoff: hanging");
        await budget.CancelAsync();
        await creation.Awaiting(static task => task).Should().ThrowAsync<OperationCanceledException>();
        using var cleaning = new CancellationTokenSource();
        var cleanup = instances.DisposeAsync(instanceId, cleaning.Token);

        await cleaning.CancelAsync();
        await cleanup.Awaiting(static task => task).Should().ThrowAsync<OperationCanceledException>();

        using var again = new CancellationTokenSource();
        var second = instances.CreateAsync(Creation(instanceId, digest), again.Token);
        await rig.Logs.WaitForAsync(static entry => entry.Message == "sonoff: hanging", 2);
        await again.CancelAsync();
        await second.Awaiting(static task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(ScopeTargets.Open)]
    [InlineData(ScopeTargets.Close)]
    public async Task A_process_that_does_not_answer_for_a_scope_ends(string target)
    {
        await using var rig = new NativeRig();
        var (instances, scopes) = Hosts(rig);
        var digest = rig.Offer((LifecycleTargets.Create, Created), (target, "stopped"));
        var (instanceId, binding) = (Guid.NewGuid(), Guid.NewGuid());
        await instances.CreateAsync(Creation(instanceId, digest), Token);
        var end = instances.EndOf(instanceId)!;

        var use = UseScopeAsync(scopes, binding, digest);
        await rig.PassTimeUntilAsync(use.ContinueWith(static _ => { }, TaskScheduler.Default));
        await rig.PassTimeUntilAsync(end);

        (await end).Message.Should().StartWith($"The plugin's process did not answer {ScopeTargets.Close} in time and was ended.");
        scopes.Find(new PoolRequestContext(Fatal, Meta(PoolRequestMeta.Binding, binding))).Should().BeNull();
    }

    [Fact]
    public async Task The_health_of_a_process_that_does_not_answer_is_given_up()
    {
        await using var rig = new NativeRig();
        var (instances, _) = Hosts(rig);
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer((LifecycleTargets.Create, Created), (LifecycleTargets.Health, "stopped"))), Token);

        var health = instances.HealthAsync(instanceId, Token);
        await rig.PassTimeUntilAsync(health.ContinueWith(static _ => { }, TaskScheduler.Default));

        (await health.Awaiting(static task => task).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_process_that_hangs_at_its_stop_is_killed(bool poolStops)
    {
        await using var rig = new NativeRig();
        var (instances, _) = Hosts(rig);
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer((LifecycleTargets.Create, Created), ("library.stop", "hang"))), Token);
        var plugin = PluginOf(instances, instanceId);

        var stop = poolStops ? rig.Native.DisposeAsync().AsTask() : StopWhenUnusedAsync(rig, instances, instanceId, plugin);
        await rig.Logs.WaitForAsync(static entry => entry.Message == "sonoff: hanging");
        await rig.PassTimeUntilAsync(stop);

        (await plugin.Ended).Text.Should().Be("The plugin's process was ended by the signal SIGKILL.");
    }

    [Fact]
    public async Task A_process_over_its_memory_limit_ends_alone_and_says_how()
    {
        await using var rig = new NativeRig(memoryLimitBytes: 64 << 20);
        var (instances, _) = Hosts(rig);
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer((LifecycleTargets.Create, Created), (Fatal, "memory"))), Token);
        var end = instances.EndOf(instanceId)!;

        await CallFatalAsync(instances, instanceId);

        (await end.WaitAsync(NativeRig.HangGuard)).Message.Should().Be("The plugin's process was ended by the signal SIGABRT.");
    }

    [Theory]
    [InlineData(0, "files")]
    [InlineData(5, "signals")]
    public async Task What_the_kernel_cannot_refuse_a_plugin_is_reported_once(int landlock, string missing)
    {
        var tools = Directory.CreateTempSubdirectory("native-tools-");
        try
        {
            var launcher = Path.Combine(tools.FullName, "reeve-launch");
            await File.WriteAllTextAsync(launcher, $"#!/bin/sh\nif [ \"$1\" = --landlock ]; then echo {landlock}; else exec {NativeTestTools.Launcher} \"$@\"; fi\n", Token);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            await using var rig = new NativeRig(launcherDirectory: tools.FullName);
            var (instances, _) = Hosts(rig);

            await instances.CreateAsync(Creation(Guid.NewGuid(), rig.Offer((LifecycleTargets.Create, Created))), Token);
            await instances.CreateAsync(Creation(Guid.NewGuid(), rig.Offer((LifecycleTargets.Create, Created), ("other", "build"))), Token);

            rig.Logs.Entries.Where(static entry => entry.Level == LogLevel.Warning).Should().ContainSingle().Which.Message.Should().Contain("Landlock").And.Contain(missing);
        }
        finally
        {
            tools.Delete(recursive: true);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (NativeInstanceRuntime Instances, NativeScopeHost Scopes) Hosts(NativeRig rig) =>
        (new NativeInstanceRuntime(rig.Native, null!), new NativeScopeHost(rig.Native, null!));

    private static async Task StopWhenUnusedAsync(NativeRig rig, NativeInstanceRuntime instances, Guid instanceId, NativePlugin plugin)
    {
        await instances.DisposeAsync(instanceId, Token);
        rig.Time.Advance(NativePluginHost.IdleTime);
        await plugin.Ended;
    }

    private static async Task UseScopeAsync(NativeScopeHost scopes, Guid binding, string digest)
    {
        await scopes.OpenAsync(Opening(binding, digest), describe: false, Token);
        await scopes.CloseAsync(binding, Token);
    }

    private static async Task CallFatalAsync(NativeInstanceRuntime instances, Guid instanceId) =>
        (await instances.Find(Context(instanceId))!.Awaiting(use => use.ForwardAsync(Context(instanceId), default, Token)).Should().ThrowAsync<PoolCallException>())
            .Which.Code.Should().Be(PoolCallCodes.SessionEnded);

    private static NativePlugin PluginOf(NativeInstanceRuntime instances, Guid instanceId) => instances.Find(Context(instanceId))!.Plugin;

    private static PoolRequestContext Context(Guid instanceId) => new(Fatal, Meta(PoolRequestMeta.Subject, instanceId));

    private static Dictionary<string, string> Meta(string name, Guid id) => new() { [name] = id.ToString("N") };

    private static ScopeGrant Grant(string digest) => new(NativeRig.TypeId, "plugin", string.Empty, "replica-1", [], true, [], 2, [], null, 100, digest);

    private static CreateInstanceRequest Creation(Guid instanceId, string digest) =>
        new(instanceId, Guid.NewGuid(), new Dictionary<string, string>(), Grant(digest));

    private static ReadOnlyMemory<byte> Opening(Guid binding, string digest) =>
        JsonSerializer.SerializeToUtf8Bytes(new OpenScopeRequest(binding, Guid.NewGuid(), Grant(digest)), PoolPluginJson.Default.OpenScopeRequest);
}

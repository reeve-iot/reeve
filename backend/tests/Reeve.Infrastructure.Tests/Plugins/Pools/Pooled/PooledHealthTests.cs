using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledHealthTests
{
    private const string Source = "dev-1";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task The_first_read_after_start_is_the_start_answer()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("health", "degraded"));

        await instance.Plugin.StartAsync(CancellationToken.None);
        var first = instance.Plugin.GetHealth();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);

        first.Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Calls.CountOf(LifecycleTargets.Health).Should().Be(1);
    }

    [Fact]
    public async Task A_read_returns_the_last_report_and_refreshes_in_the_background()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        await instance.Plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync(Source, "set-health", "\"Degraded\"", CancellationToken.None);

        var stale = instance.Plugin.GetHealth();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);
        var fresh = instance.Plugin.GetHealth();

        stale.Status.Should().Be(PluginHealthStatus.Healthy);
        fresh.Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task Concurrent_reads_start_one_refresh()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var hold = rig.Calls.HoldCalls(LifecycleTargets.Health);

        var reads = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(instance.Plugin.GetHealth)));
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Health);
        hold.Release();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);

        reads.Should().OnlyContain(report => report.Status == PluginHealthStatus.Healthy);
        rig.Calls.CountOf(LifecycleTargets.Health).Should().Be(1);
    }

    [Fact]
    public async Task A_health_refresh_that_misses_its_deadline_reports_unhealthy()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        await instance.Plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync(Source, "set-health-mode", "\"hang\"", CancellationToken.None);

        instance.Plugin.GetHealth();
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Health);
        rig.Time.Advance(PoolDeadlines.Health);
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);

        var report = instance.Plugin.GetHealth();
        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        report.Message.Should().Be("The plugin's health getter did not answer within 2 s.");
    }

    [Fact]
    public async Task A_health_read_turns_unhealthy_at_its_deadline_while_the_gate_is_full()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        await instance.Plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync(Source, "set-health-mode", "\"hang\"", CancellationToken.None);
        using var release = new CancellationTokenSource();
        var fillers = Enumerable.Range(0, PoolCallLimits.MaxOutstanding)
            .Select(_ => rig.Calls.CallAsync(
                LifecycleTargets.Health,
                new InstanceRef(instance.InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.PluginHealthReport,
                new PoolCallOptions(),
                release.Token))
            .ToList();
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Health, PoolCallLimits.MaxOutstanding);

        instance.Plugin.GetHealth();
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Health);
        rig.Time.Advance(PoolDeadlines.Health);
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);

        var report = instance.Plugin.GetHealth();
        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        report.Message.Should().Be("The plugin's health getter did not answer within 2 s.");
        await release.CancelAsync();
        foreach (var filler in fillers)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filler);
        }
    }

    [Fact]
    public async Task A_health_getter_that_throws_reports_unhealthy()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        await instance.Plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync(Source, "set-health-mode", "\"throw\"", CancellationToken.None);

        instance.Plugin.GetHealth();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);

        var report = instance.Plugin.GetHealth();
        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        report.Message.Should().StartWith("The plugin's health getter threw ").And.Contain("health refused");
    }

    [Theory]
    [InlineData(PluginCallCodes.PluginArgumentInvalid)]
    [InlineData(PluginCallCodes.PluginForwardedAgain)]
    public async Task A_health_getter_failing_with_a_plugin_code_reports_unhealthy_with_the_getters_message(string code)
    {
        var health = new PooledHealth(() => throw new PoolCallException(code, "the getter refused"), () => PooledCallFailures.NotConnected(PoolIds.Default), new FakeTimeProvider());

        health.Read();
        await health.Settled.WaitAsync(HangGuard);

        health.Current.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Current.Message.Should().Be("The plugin's health getter threw the getter refused");
    }

    [Fact]
    public async Task A_read_returns_while_the_refresh_is_stuck_sending()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var block = rig.Calls.BlockCalls(LifecycleTargets.Health);

        var read = Task.Run(instance.Plugin.GetHealth);
        var report = await read.WaitAsync(HangGuard);
        await block.Entered.WaitAsync(HangGuard);
        var again = instance.Plugin.GetHealth();
        block.Release();
        await instance.Plugin.HealthSettled.WaitAsync(HangGuard);

        report.Status.Should().Be(PluginHealthStatus.Healthy);
        again.Status.Should().Be(PluginHealthStatus.Healthy);
        rig.Calls.CountOf(LifecycleTargets.Health).Should().Be(1);
    }

    [Fact]
    public async Task A_plugin_that_has_not_started_reports_unknown_without_a_pool_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();

        var report = instance.Plugin.GetHealth();

        report.Status.Should().Be(PluginHealthStatus.Unknown);
        rig.Calls.Targets.Should().BeEmpty();
    }
}

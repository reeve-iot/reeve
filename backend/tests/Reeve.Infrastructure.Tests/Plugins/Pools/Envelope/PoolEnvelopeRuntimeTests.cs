using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolEnvelopeRuntimeTests : IAsyncLifetime
{
    private readonly Guid key = Guid.NewGuid();
    private PoolEnvelopeRuntime probing = null!;
    private PoolEnvelopeRuntime real = null!;

    public ValueTask InitializeAsync()
    {
        var instances = new PoolHandlerRegistry();
        instances.Handle("test.instance.probe", PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.InstanceRef, (request, _, _) => Task.FromResult(request));
        instances.Seal();
        var scopes = new PoolHandlerRegistry();
        scopes.Seal();
        var lifecycle = new PoolHandlerRegistry();
        lifecycle.Seal();
        probing = new PoolEnvelopeRuntime(instances, scopes, lifecycle, new BindingHomes(), TimeProvider.System, NullLogger.Instance, ScriptedLifecycle.Idle(), InertScopeHost.Instance);
        real = PoolEnvelopeRuntime.ForPool(new FixedObservers(null), PoolFileDirectory.Resolve("garage", Path.GetTempPath()), TimeProvider.System, NullLoggerFactory.Instance, new UnusedInstanceCalls(), new LocalOnlyObservations(), "silo-test");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await probing.DisposeAsync();
        await real.DisposeAsync();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"instanceId\":\"KEY\"}")]
    [InlineData("{\"InstanceId\":\"KEY\"}")]
    public async Task A_request_that_names_the_instance_of_the_grain_or_none_reaches_the_handler_with_the_id_of_the_grain(string payload)
    {
        var result = await probing.CallInstanceAsync(key, Call("test.instance.probe", payload.Replace("KEY", key.ToString())), CancellationToken.None);

        var ok = result.Should().BeOfType<CallResult.Ok>().Subject;
        JsonDocument.Parse(ok.Payload).RootElement.GetProperty("instanceId").GetGuid().Should().Be(key);
    }

    [Theory]
    [InlineData("{\"instanceId\":\"OTHER\"}")]
    [InlineData("{\"InstanceId\":\"OTHER\"}")]
    [InlineData("{\"INSTANCEID\":\"OTHER\"}")]
    [InlineData("{\"instanceId\":\"KEY\",\"InstanceId\":\"OTHER\"}")]
    [InlineData("{\"InstanceId\":\"OTHER\",\"instanceId\":\"KEY\"}")]
    [InlineData("{\"instanceId\":7}")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task A_request_that_names_another_instance_in_any_spelling_or_is_no_object_is_refused_before_a_handler_runs(string payload)
    {
        var text = payload.Replace("KEY", key.ToString()).Replace("OTHER", Guid.NewGuid().ToString());

        var result = await probing.CallInstanceAsync(key, Call("test.instance.probe", text), CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.MalformedRequest);
    }

    [Theory]
    [InlineData(LifecycleTargets.Create)]
    [InlineData(LifecycleTargets.Start)]
    [InlineData(LifecycleTargets.Stop)]
    [InlineData(LifecycleTargets.Dispose)]
    [InlineData(LifecycleTargets.Describe)]
    [InlineData(DrainTargets.Capture)]
    [InlineData(DrainTargets.Restore)]
    [InlineData(ScopeTargets.Open)]
    [InlineData(ScopeTargets.Close)]
    [InlineData(ScopeTargets.Release)]
    public async Task Neither_kind_of_grain_reaches_a_lifecycle_or_scope_management_target(string target)
    {
        var onInstance = await real.CallInstanceAsync(key, Call(target, $"{{\"instanceId\":\"{key}\"}}"), CancellationToken.None);
        var onScope = await real.CallScopeAsync("fixture.plugin", key, Call(target, "{}"), CancellationToken.None);

        onInstance.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.TargetUnknown);
        onScope.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.TargetUnknown);
        real.LifecycleHandlers.TryFind(target, out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_instance_grain_serves_instance_targets_only_and_a_scope_grain_scope_targets_only()
    {
        var instanceTargetOnScope = await real.CallScopeAsync("fixture.plugin", key, Call(LifecycleTargets.Health, "{}"), CancellationToken.None);
        var scopeTargetOnInstance = await real.CallInstanceAsync(key, Call(BlockTargets.Execute, $"{{\"instanceId\":\"{key}\"}}"), CancellationToken.None);
        var instanceTargetOnInstance = await real.CallInstanceAsync(key, Call(LifecycleTargets.Health, $"{{\"instanceId\":\"{key}\"}}"), CancellationToken.None);

        instanceTargetOnScope.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.TargetUnknown);
        scopeTargetOnInstance.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.TargetUnknown);
        instanceTargetOnInstance.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task Each_kind_of_grain_answers_busy_beyond_the_inbound_limit_of_a_session_and_serves_again_when_a_call_ends()
    {
        var limit = PoolCallLimits.MaxConcurrentInbound;
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new SemaphoreSlim(0);
        var instances = new PoolHandlerRegistry();
        instances.Handle("test.hold", (_, _, _) =>
        {
            entered.Release();
            return release.Task;
        });
        instances.Seal();
        var scopes = new PoolHandlerRegistry();
        scopes.Handle("test.hold", (_, _, _) =>
        {
            entered.Release();
            return release.Task;
        });
        scopes.Seal();
        var lifecycle = new PoolHandlerRegistry();
        lifecycle.Seal();
        await using var runtime = new PoolEnvelopeRuntime(instances, scopes, lifecycle, new BindingHomes(), TimeProvider.System, NullLogger.Instance, ScriptedLifecycle.Idle(), InertScopeHost.Instance);
        var held = Enumerable.Range(0, limit).Select(_ => runtime.CallInstanceAsync(key, Call("test.hold", "{}"), CancellationToken.None))
            .Concat(Enumerable.Range(0, limit).Select(_ => runtime.CallScopeAsync("fixture.plugin", key, Call("test.hold", "{}"), CancellationToken.None))).ToList();
        for (var index = 0; index < 2 * limit; index++)
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(60));
        }

        var onInstance = await runtime.CallInstanceAsync(key, Call("test.hold", "{}"), CancellationToken.None);
        var onScope = await runtime.CallScopeAsync("fixture.plugin", key, Call("test.hold", "{}"), CancellationToken.None);
        release.SetResult(JsonSerializer.SerializeToElement(1));
        await Task.WhenAll(held);
        var after = await runtime.CallInstanceAsync(key, Call("test.hold", "{}"), CancellationToken.None);

        onInstance.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.Busy);
        onScope.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.Busy);
        after.Should().BeOfType<CallResult.Ok>();
    }

    [Fact]
    public async Task Every_calling_backend_process_has_the_places_of_a_pool_process_to_itself_and_calls_without_a_name_share_theirs()
    {
        var limit = PoolCallLimits.MaxConcurrentInbound;
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new SemaphoreSlim(0);
        PoolHandlerRegistry Holding()
        {
            var handlers = new PoolHandlerRegistry();
            handlers.Handle("test.hold", (_, _, _) =>
            {
                entered.Release();
                return release.Task;
            });
            handlers.Seal();
            return handlers;
        }

        var lifecycle = new PoolHandlerRegistry();
        lifecycle.Seal();
        await using var runtime = new PoolEnvelopeRuntime(Holding(), Holding(), lifecycle, new BindingHomes(), TimeProvider.System, NullLogger.Instance, ScriptedLifecycle.Idle(), InertScopeHost.Instance);
        Task<CallResult> OnInstance(string? caller) => runtime.CallInstanceAsync(key, Call("test.hold", "{}") with { Caller = caller }, CancellationToken.None);
        Task<CallResult> OnScope(string? caller) => runtime.CallScopeAsync("fixture.plugin", key, Call("test.hold", "{}") with { Caller = caller }, CancellationToken.None);
        var callers = new[] { "backend-a", "backend-b", null };
        var held = callers.SelectMany(caller => Enumerable.Range(0, limit).SelectMany(_ => new[] { OnInstance(caller), OnScope(caller) })).ToList();
        for (var index = 0; index < held.Count; index++)
        {
            (await entered.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();
        }

        var over = await Task.WhenAll(callers.SelectMany(caller => new[] { OnInstance(caller), OnScope(caller) }));
        release.SetResult(JsonSerializer.SerializeToElement(1));

        over.Should().AllSatisfy(result => result.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PoolCallCodes.Busy));
        (await Task.WhenAll(held)).Should().AllBeOfType<CallResult.Ok>();
    }

    private static PoolCall Call(string target, string payload) => new(target, Encoding.UTF8.GetBytes(payload), null, null);
}

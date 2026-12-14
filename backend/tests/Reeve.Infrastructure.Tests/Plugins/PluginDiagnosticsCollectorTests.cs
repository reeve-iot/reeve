using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDiagnosticsCollectorTests
{
    private static (PluginDiagnosticsService Service, ILogger<PluginDiagnosticsService> Logger)
        BuildService(int timeoutSeconds = 3, TimeProvider? time = null)
    {
        var logger = Substitute.For<ILogger<PluginDiagnosticsService>>();
        var options = Options.Create(new PluginsOptions
        {
            Diagnostics = new PluginDiagnosticsOptions { CollectTimeoutSeconds = timeoutSeconds }
        });

        var service = new PluginDiagnosticsService(
            null!,
            null!,
            null!,
            null!,
            null!,
            options,
            Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            logger,
            Substitute.For<Reeve.Infrastructure.Plugins.IPluginHealthView>(),
            Reeve.Tests.Shared.FixedPoolHostRule.Never(),
            time);

        return (service, logger);
    }

    private static async Task<IReadOnlyDictionary<string, object?>> InvokeCollectAsync(
        PluginDiagnosticsService service,
        IPluginDiagnostics collector,
        Guid? instanceId = null)
    {
        var method = typeof(PluginDiagnosticsService)
            .GetMethod("CollectPluginCustomDataAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CollectPluginCustomDataAsync not found via reflection.");

        var result = method.Invoke(service, [collector, instanceId ?? Guid.NewGuid(), CancellationToken.None])
            ?? throw new InvalidOperationException("Invoke returned null.");

        return await (Task<IReadOnlyDictionary<string, object?>>)result;
    }

    [Fact]
    public void Payload_without_PluginCustomData_serialises_without_the_key()
    {
        var payload = new PluginDiagnosticsPayload(
            PluginTypeId: "test-plugin",
            DisplayName: "Test",
            Version: null,
            AssemblyPath: null,
            InstanceId: Guid.NewGuid(),
            CreatedAtUtc: DateTimeOffset.UtcNow,
            LastStartedAtUtc: null,
            RestartCount: 0,
            CurrentHealth: "Healthy",
            FaultedReason: null,
            ConfigRedacted: new Dictionary<string, System.Text.Json.Nodes.JsonNode?>(),
            LastAuditEntries: Array.Empty<PluginDiagnosticsAuditEntry>(),
            LastDeviceEvents: Array.Empty<PluginDiagnosticsDeviceEvent>(),
            PluginCustomData: null,
            View: null,
            ReplicaId: "replica-a");

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        json.Should().NotContain("pluginCustomData",
            "key must be absent (not present-with-null) when plugin does not implement IPluginDiagnostics");
    }

    [Fact]
    public async Task CollectAsync_returns_plugin_data_when_collector_succeeds()
    {
        var (svc, _) = BuildService();
        var fakeCollector = new FakeCollector(new Dictionary<string, object?>
        {
            ["foo"] = "bar",
            ["count"] = 42
        });

        var result = await InvokeCollectAsync(svc, fakeCollector);

        result.Should().ContainKey("foo");
        result["foo"].Should().Be("bar");
        result.Should().ContainKey("count");
    }

    [Fact]
    public async Task CollectAsync_timeout_envelope_when_cooperative_slow_collector()
    {
        var clock = new TimerCountingTimeProvider();
        var (svc, _) = BuildService(timeoutSeconds: 3, clock);

        var collecting = InvokeCollectAsync(svc, new SlowCooperativeCollector());
        await clock.WaitForTimersAsync(2);
        collecting.IsCompleted.Should().BeFalse("the budget has not run out yet");
        clock.Advance(TimeSpan.FromSeconds(3));
        var result = await collecting.WaitAsync(TimeSpan.FromSeconds(30));

        result.Should().ContainKey("_error");
        result["_error"].Should().Be("timeout");
    }

    [Fact]
    public async Task CollectAsync_timeout_envelope_when_uncooperative_slow_collector()
    {
        var clock = new TimerCountingTimeProvider();
        var (svc, _) = BuildService(timeoutSeconds: 3, clock);
        using var release = new ManualResetEventSlim();
        try
        {
            var collecting = InvokeCollectAsync(svc, new SlowUncooperativeCollector(release));
            await clock.WaitForTimersAsync(2);
            collecting.IsCompleted.Should().BeFalse("the budget has not run out yet");
            clock.Advance(TimeSpan.FromSeconds(3));
            var result = await collecting.WaitAsync(TimeSpan.FromSeconds(30));

            result.Should().ContainKey("_error");
            result["_error"].Should().Be("timeout");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task CollectAsync_error_envelope_when_collector_throws()
    {
        var (svc, _) = BuildService();
        var throwingCollector = new ThrowingCollector(new InvalidOperationException("boom"));

        var result = await InvokeCollectAsync(svc, throwingCollector);

        result.Should().ContainKey("_error");
        result["_error"].Should().Be("InvalidOperationException");
        result.Should().ContainKey("_message");
        result["_message"].Should().Be("boom");
    }

    [Fact]
    public async Task CollectAsync_no_exception_propagates_from_throwing_collector()
    {
        var (svc, _) = BuildService();
        var throwingCollector = new ThrowingCollector(new ArgumentException("unexpected"));

        var ex = await Record.ExceptionAsync(() => InvokeCollectAsync(svc, throwingCollector));
        ex.Should().BeNull("exceptions from CollectAsync must never propagate out of the service");
    }

    [Fact]
    public async Task CollectAsync_logs_warning_not_error_when_collector_throws()
    {
        var (svc, logger) = BuildService();
        var throwingCollector = new ThrowingCollector(new InvalidOperationException("boom"));
        var instanceId = Guid.NewGuid();

        await InvokeCollectAsync(svc, throwingCollector, instanceId);

        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        logger.DidNotReceive().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        logger.DidNotReceive().Log(
            LogLevel.Critical,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task CollectAsync_redacts_top_level_sensitive_keys()
    {
        var (svc, _) = BuildService();
        var collector = new FakeCollector(new Dictionary<string, object?>
        {
            ["ApiKey"] = "secret-key-value",
            ["authToken"] = "secret-token-value",
            ["clientSecret"] = "secret-secret-value",
            ["loginPassword"] = "secret-password-value",
            ["safeField"] = "safe-value",
        });

        var result = await InvokeCollectAsync(svc, collector);

        result["ApiKey"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["authToken"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["clientSecret"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["loginPassword"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["safeField"].Should().Be("safe-value", "non-sensitive fields must pass through");
    }

    [Fact]
    public async Task CollectAsync_redacts_nested_sensitive_keys_depth_3()
    {
        var (svc, _) = BuildService();
        var collector = new FakeCollector(new Dictionary<string, object?>
        {
            ["level1"] = new Dictionary<string, object?>
            {
                ["level2"] = new Dictionary<string, object?>
                {
                    ["level3"] = new Dictionary<string, object?>
                    {
                        ["apiToken"] = "deep-secret",
                        ["visible"] = "ok",
                    }
                }
            }
        });

        var result = await InvokeCollectAsync(svc, collector);

        var l1 = result["level1"].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        var l2 = l1["level2"].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        var l3 = l2["level3"].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        l3["apiToken"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder,
            "redaction must recurse at least 3 levels deep");
        l3["visible"].Should().Be("ok");
    }

    [Fact]
    public async Task CollectAsync_redacts_sensitive_keys_inside_array_of_dicts()
    {
        var (svc, _) = BuildService();
        var collector = new FakeCollector(new Dictionary<string, object?>
        {
            ["items"] = new List<object?>
            {
                new Dictionary<string, object?> { ["Token"] = "token-1", ["id"] = 1 },
                new Dictionary<string, object?> { ["Token"] = "token-2", ["id"] = 2 },
            }
        });

        var result = await InvokeCollectAsync(svc, collector);

        var items = result["items"].Should().BeAssignableTo<System.Collections.IEnumerable>().Subject;
        var list = items.Cast<object?>().ToList();
        list.Should().HaveCount(2);

        var first = list[0].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        first["Token"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder,
            "Token suffix is sensitive — must be redacted inside arrays");
        first["id"].Should().Be(1);

        var second = list[1].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        second["Token"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
    }

    [Fact]
    public async Task CollectAsync_error_envelope_keys_use_leading_underscore()
    {
        var (svc, _) = BuildService();
        var throwingCollector = new ThrowingCollector(new InvalidOperationException("boom"));

        var result = await InvokeCollectAsync(svc, throwingCollector);

        result.Keys.Should().Contain("_error", "leading underscore avoids collision with plugin keys");
        result.Keys.Should().Contain("_message");
        result.Keys.Should().NotContain("error");
        result.Keys.Should().NotContain("message");
    }

    [Fact]
    public async Task CollectAsync_too_large_envelope_when_payload_exceeds_1mb()
    {
        var (svc, _) = BuildService();

        var bigValue = new string('x', 2100);
        var bigDict = Enumerable.Range(0, 520)
            .ToDictionary(i => $"field{i:D4}", _ => (object?)bigValue);

        var collector = new FakeCollector(bigDict);

        var result = await InvokeCollectAsync(svc, collector);

        result.Should().ContainKey("_error");
        result["_error"].Should().Be("too_large",
            "payload exceeding 1 MB must return the too_large envelope");
        result.Should().ContainKey("sizeBytes",
            "sizeBytes must be present in the too_large envelope");
        var sizeBytes = Convert.ToInt64(result["sizeBytes"]);
        sizeBytes.Should().BeGreaterThan(1_048_576);
    }

    [Fact]
    public async Task A_diagnostics_answer_over_the_frame_gives_the_too_large_envelope()
    {
        var (svc, _) = BuildService();
        var collector = new ThrowingCollector(new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(
            Reeve.PluginHost.Protocol.Session.PoolCallCodes.ResponseTooLarge, "The response does not fit into a frame."));

        var result = await InvokeCollectAsync(svc, collector);

        result.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("_error", "too_large"));
    }
}

public sealed class PluginDiagnosticsRedactionTests
{
    [Fact]
    public void RedactCustomData_flat_sensitive_keys()
    {
        var data = new Dictionary<string, object?>
        {
            ["ApiKey"] = "secret",
            ["authToken"] = "tok",
            ["hmacSecret"] = "hmac",
            ["loginPassword"] = "pw",
            ["safeField"] = "visible",
        };

        var result = PluginDiagnosticsService.RedactCustomData(data);

        result["ApiKey"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["authToken"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["hmacSecret"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["loginPassword"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        result["safeField"].Should().Be("visible");
    }

    [Fact]
    public void RedactCustomData_nested_dict_sensitive_keys()
    {
        var data = new Dictionary<string, object?>
        {
            ["config"] = new Dictionary<string, object?>
            {
                ["apiToken"] = "tok-inside",
                ["host"] = "localhost",
            }
        };

        var result = PluginDiagnosticsService.RedactCustomData(data);

        var nested = result["config"].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        nested["apiToken"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder,
            "redaction must recurse into nested dictionaries");
        nested["host"].Should().Be("localhost");
    }

    [Fact]
    public void RedactCustomData_array_of_dicts_sensitive_keys()
    {
        var data = new Dictionary<string, object?>
        {
            ["entries"] = new List<object?>
            {
                new Dictionary<string, object?> { ["Token"] = "t1", ["name"] = "a" },
                new Dictionary<string, object?> { ["Token"] = "t2", ["name"] = "b" },
            }
        };

        var result = PluginDiagnosticsService.RedactCustomData(data);

        var entries = result["entries"].Should().BeAssignableTo<System.Collections.IEnumerable>().Subject;
        var list = entries.Cast<object?>().ToList();
        foreach (var item in list)
        {
            var d = item.Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
            d["Token"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder,
                "Token in array elements must be redacted");
        }
    }
}

file sealed class FakeCollector(IReadOnlyDictionary<string, object?> data) : IPluginDiagnostics
{
    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
        => Task.FromResult(data);
}

file sealed class SlowCooperativeCollector : IPluginDiagnostics
{
    public async Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new Dictionary<string, object?> { ["data"] = "late" };
    }
}

file sealed class SlowUncooperativeCollector(ManualResetEventSlim release) : IPluginDiagnostics
{
    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            release.Wait();
            return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["data"] = "late" };
        });
    }
}

file sealed class ThrowingCollector(Exception exception) : IPluginDiagnostics
{
    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
        => throw exception;
}

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;

namespace Reeve.Infrastructure.Tests.Alerts;

public sealed class CoalescingAlertRegistryTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly IAlertRegistry store = Substitute.For<IAlertRegistry>();
    private readonly AlertRaiseBuffer buffer = AlertRaiseBufferTests.NewBuffer();
    private readonly CoalescingAlertRegistry registry;
    private readonly ServiceProvider services;

    public CoalescingAlertRegistryTests()
    {
        services = new ServiceCollection().AddKeyedSingleton(CoalescingAlertRegistry.StoreKey, store).BuildServiceProvider();
        registry = new CoalescingAlertRegistry(services.GetRequiredService<IServiceScopeFactory>(), buffer);
    }

    [Fact]
    public async Task A_condition_raise_is_written_at_once_and_never_buffered()
    {
        var request = Condition(IssueSeverity.Critical);

        await registry.RaiseAsync(request, 1);

        await store.Received(1).RaiseAsync(request, 1, Arg.Any<CancellationToken>());
        (await registry.FlushAsync(CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task A_high_rate_event_raise_waits_in_the_buffer_and_is_written_merged_on_flush()
    {
        var first = Denied("a.example", "first");
        var latest = Denied("a.example", "latest");

        await registry.RaiseAsync(first, 2);
        await registry.RaiseAsync(latest, 3);

        await store.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
        (await registry.FlushAsync(CancellationToken.None)).Should().Be(1);
        await store.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Payload.Message == "latest"), 5, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_event_that_is_not_high_rate_is_written_at_once()
    {
        var request = Event(AlertKindCatalog.All["automation.disabled"], new Dictionary<string, string?> { ["automationId"] = Guid.NewGuid().ToString() });

        await registry.RaiseAsync(request, 1);

        await store.Received(1).RaiseAsync(request, 1, Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(UnwritableRaises))]
    public async Task A_raise_the_store_could_never_write_is_refused_at_enqueue_and_nothing_is_buffered(AlertRaiseRequest request, int delta)
    {
        var raise = () => registry.RaiseAsync(request, delta);

        await raise.Should().ThrowAsync<ArgumentException>();
        (await registry.FlushAsync(CancellationToken.None)).Should().Be(0);
        await store.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    public static IEnumerable<object[]> UnwritableRaises()
    {
        var denied = Denied("a.example", "x");
        yield return [denied with { Payload = new AlertPayload(new string('m', 2001), null, null, null, null) }, 1];
        yield return [denied with { Payload = new AlertPayload("m", new string('h', 4001), null, null, null) }, 1];
        yield return [denied with { Payload = new AlertPayload("m", null, null, new string('d', 2001), null) }, 1];
        yield return [denied with { Payload = new AlertPayload("m", null, new string('f', 129), null, null) }, 1];
        yield return [denied with { Payload = new AlertPayload("m", null, null, null, "{not json") }, 1];
        yield return [denied with { Payload = new AlertPayload("  ", null, null, null, null) }, 1];
        yield return [denied with { RaisedAtUtc = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.FromHours(2)) }, 1];
        yield return [denied with { Severity = IssueSeverity.Warning }, 1];
        yield return [denied, 0];
        var condition = Condition(IssueSeverity.Warning);
        yield return [condition with { Payload = new AlertPayload(new string('m', 2001), null, null, null, null) }, 1];
    }

    [Fact]
    public async Task Text_at_exactly_the_column_size_is_accepted()
    {
        var request = Denied("a.example", "x") with
        {
            Payload = new AlertPayload(new string('m', 2000), new string('h', 4000), new string('f', 128), new string('d', 2000), "{}")
        };

        var raise = () => registry.RaiseAsync(request, 1);

        await raise.Should().NotThrowAsync();
        (await registry.FlushAsync(CancellationToken.None)).Should().Be(1);
    }

    [Fact]
    public async Task A_conditional_clear_passes_its_limit_to_the_store_and_returns_the_store_answer()
    {
        var target = Denied("a.example", "m");
        store.ClearAsync(target.Fingerprint.Hash, Now, Now.AddSeconds(-1), Arg.Any<CancellationToken>()).Returns(false);

        (await registry.ClearAsync(target.Fingerprint.Hash, Now, unlessSeenAfter: Now.AddSeconds(-1))).Should().BeFalse();
    }

    [Fact]
    public async Task A_roll_clear_passes_its_intent_to_the_store_and_returns_the_store_answer()
    {
        var hash = PluginIssueAlerts.FingerprintOf(Guid.NewGuid(), "workload.web.module_swap_incomplete").Hash;
        var intent = Guid.NewGuid();
        store.ClearRollAsync(hash, intent, Now, Arg.Any<CancellationToken>()).Returns(true);

        (await registry.ClearRollAsync(hash, intent, Now)).Should().BeTrue();

        await store.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task A_permanently_refused_buffered_raise_is_dropped_and_blocks_no_clear()
    {
        var bad = Denied("bad.example", "bad");
        var good = Denied("good.example", "good");
        await registry.RaiseAsync(bad);
        await registry.RaiseAsync(good);
        store.RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Payload.Message == "bad"), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new DbUpdateException("bad", new PostgresException("bad", "ERROR", "ERROR", "22001")));
        store.ClearAsync(good.Fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>()).Returns(true);

        (await registry.ClearAsync(good.Fingerprint.Hash, Now)).Should().BeTrue();
        await registry.ClearAsync(bad.Fingerprint.Hash, Now);
        await registry.FlushAsync(CancellationToken.None);

        await store.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Payload.Message == "bad"), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await store.Received(1).ClearAsync(bad.Fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_explicit_write_first_writes_the_buffered_raises_of_its_own_fingerprint_and_only_those()
    {
        var target = Denied("target.example", "target");
        var other = Denied("other.example", "other");
        await registry.RaiseAsync(target, 2);
        await registry.RaiseAsync(other, 1);

        await registry.ClearAsync(target.Fingerprint.Hash, Now);

        Received.InOrder(() =>
        {
            store.RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Payload.Message == "target"), 2, Arg.Any<CancellationToken>());
            store.ClearAsync(target.Fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>());
        });
        await store.DidNotReceive().RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Payload.Message == "other"), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_explicit_write_is_not_failed_by_a_transient_failure_of_another_fingerprint()
    {
        var target = Denied("target.example", "target");
        var other = Denied("other.example", "other");
        await registry.RaiseAsync(target);
        await registry.RaiseAsync(other);
        store.RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Payload.Message == "other"), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new TimeoutException("down"));

        var clear = () => registry.ClearAsync(target.Fingerprint.Hash, Now);

        await clear.Should().NotThrowAsync();
        await store.Received(1).ClearAsync(target.Fingerprint.Hash, Now, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_explicit_write_does_not_run_when_its_own_buffered_raise_cannot_be_written_yet()
    {
        var target = Denied("target.example", "target");
        await registry.RaiseAsync(target);
        store.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ => throw new TimeoutException("down"));

        var clear = () => registry.ClearAsync(target.Fingerprint.Hash, Now);

        await clear.Should().ThrowAsync<TimeoutException>();
        await store.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task Every_explicit_operation_flushes_its_fingerprint_first()
    {
        var target = Denied("target.example", "target");
        var hash = target.Fingerprint.Hash;
        var operations = new Func<Task>[]
        {
            () => registry.ClearAsync(hash, Now),
            () => registry.ClearRollAsync(hash, Guid.NewGuid(), Now),
            () => registry.AcknowledgeAsync(hash, Guid.NewGuid(), Now),
            () => registry.SnoozeAsync(hash, TimeSpan.FromHours(1), null, null, Now),
            () => registry.SilenceAsync(hash, null, null, Now),
            () => registry.RemoveSuppressionAsync(hash, AlertSuppressionMode.Silenced, Now)
        };

        foreach (var operation in operations)
        {
            store.ClearReceivedCalls();
            await registry.RaiseAsync(target);
            await operation();
            await store.Received(1).RaiseAsync(Arg.Any<AlertRaiseRequest>(), 1, Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task Stopping_the_flush_service_writes_what_is_buffered()
    {
        await registry.RaiseAsync(Denied("a.example", "a"), 4);
        var flush = new AlertRaiseFlushHostedService(registry, NullLogger<AlertRaiseFlushHostedService>.Instance);

        await flush.StopAsync(CancellationToken.None);

        await store.Received(1).RaiseAsync(Arg.Any<AlertRaiseRequest>(), 4, Arg.Any<CancellationToken>());
    }

    private static AlertRaiseRequest Denied(string host, string message) =>
        Event(AlertKindCatalog.All["egress.denied"], new Dictionary<string, string?> { ["subsystem"] = "http", ["host"] = host, ["port"] = "443" }, message);

    private static AlertRaiseRequest Event(AlertKindDefinition kind, Dictionary<string, string?> parameters, string message = "m") =>
        new(AlertFingerprint.Create(kind, parameters), kind.Severity!.Value, new AlertPayload(message, null, null, null, null), Now);

    private static AlertRaiseRequest Condition(IssueSeverity severity)
    {
        var kind = AlertKindCatalog.All["plugin.issue"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?>
        {
            ["pluginInstanceId"] = Guid.NewGuid().ToString(), ["code"] = "stuck"
        });
        return new AlertRaiseRequest(fingerprint, severity, new AlertPayload("m", null, null, null, null), Now);
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Security;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressAlertClearServiceTests
{
    private static EgressAlertClearService Service(OpenEgressAlerts open, IAlertRegistry alerts) =>
        new(open, alerts, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<EgressAlertClearService>.Instance);

    private static async Task<bool> WaitAsync(Func<bool> condition)
    {
        try { await Spin.UntilAsync(condition, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { }
        return condition();
    }

    [Fact]
    public async Task A_queued_clear_reaches_the_registry_for_that_fingerprint()
    {
        var open = new OpenEgressAlerts();
        var alerts = Substitute.For<IAlertRegistry>();
        var denial = EgressAlertFingerprint.TryCreate("core:webhook", null, "a.example", 443)!;
        open.MarkOpen(denial);
        using var stop = new CancellationTokenSource();
        var loop = Service(open, alerts).ClearLoopAsync(stop.Token);

        open.CallAllowed("core:webhook", null, "a.example", 443);

        (await WaitAsync(() => alerts.ReceivedCalls().Any())).Should().BeTrue();
        await alerts.Received(1).ClearAsync(denial.Hash, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>());
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_clear_reaches_the_registry_stamped_with_the_time_of_the_allowed_call_not_the_time_it_runs()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var open = new OpenEgressAlerts(time);
        var alerts = Substitute.For<IAlertRegistry>();
        open.MarkOpen(EgressAlertFingerprint.TryCreate("core:webhook", null, "a.example", 443)!);
        var callTime = time.GetUtcNow();
        open.CallAllowed("core:webhook", null, "a.example", 443);
        time.Advance(TimeSpan.FromMinutes(5));
        using var stop = new CancellationTokenSource();
        var loop = Service(open, alerts).ClearLoopAsync(stop.Token);

        (await WaitAsync(() => alerts.ReceivedCalls().Any())).Should().BeTrue();

        await alerts.Received(1).ClearAsync(Arg.Any<string>(), callTime, Arg.Any<CancellationToken>(), callTime);
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_failed_clear_is_retried_by_the_next_allowed_call()
    {
        var open = new OpenEgressAlerts();
        var alerts = Substitute.For<IAlertRegistry>();
        alerts.ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(_ => Task.FromException<bool>(new InvalidOperationException("store down")), _ => Task.FromResult(true));
        var denial = EgressAlertFingerprint.TryCreate("core:webhook", null, "a.example", 443)!;
        open.MarkOpen(denial);
        using var stop = new CancellationTokenSource();
        var loop = Service(open, alerts).ClearLoopAsync(stop.Token);

        open.CallAllowed("core:webhook", null, "a.example", 443);
        (await WaitAsync(() => open.Contains(denial))).Should().BeTrue("the failed clear leaves the alert open");
        open.CallAllowed("core:webhook", null, "a.example", 443);

        (await WaitAsync(() => alerts.ReceivedCalls().Count() == 2)).Should().BeTrue();
        open.Contains(denial).Should().BeFalse();
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_clear_the_registry_refuses_as_older_than_a_newer_denial_leaves_the_alert_for_the_next_success()
    {
        var open = new OpenEgressAlerts();
        var alerts = Substitute.For<IAlertRegistry>();
        alerts.ClearAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(false);
        var denial = EgressAlertFingerprint.TryCreate("core:webhook", null, "a.example", 443)!;
        open.MarkOpen(denial);
        using var stop = new CancellationTokenSource();
        var loop = Service(open, alerts).ClearLoopAsync(stop.Token);

        open.CallAllowed("core:webhook", null, "a.example", 443);

        (await WaitAsync(() => open.Contains(denial))).Should().BeTrue("a refused clear is not a cleared alert");
        await stop.CancelAsync();
        await loop;
    }
}

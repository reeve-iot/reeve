using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Alerts;

public sealed class AlertDeliveryJobTests
{
    private static readonly Guid SinkId = Guid.NewGuid();

    private readonly IAlertDeliveryOutbox outbox = Substitute.For<IAlertDeliveryOutbox>();
    private readonly INotificationSink sink = Substitute.For<INotificationSink>();
    private readonly TestOwnedContext owner = new(AlertDeliveryJob.Key);

    private AlertDeliveryJob Job()
    {
        var row = new AlertDeliveryOutboxRow
        {
            Id = 1, AlertId = Guid.NewGuid(), Fingerprint = "fp", Occurrence = 1, Severity = IssueSeverity.Error,
            SinkInstanceId = SinkId, Title = "t", Message = "m", Level = "error", State = "Pending", ClaimToken = Guid.NewGuid(),
        };
        outbox.ClaimAsync(default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<AlertDeliveryOutboxRow>>([row]));
        outbox.BeginAttemptAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<int?>(1));
        var recheck = Substitute.For<IAlertDeliveryRecheck>();
        recheck.RowsToSkipAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlySet<long>>(new HashSet<long>()));
        var resolver = Substitute.For<IAlertNotificationSinkResolver>();
        resolver.Resolve(SinkId).Returns(sink);
        var services = new ServiceCollection();
        services.AddScoped(_ => new AlertDeliveryDispatcher(outbox, recheck, resolver, NullLogger<AlertDeliveryDispatcher>.Instance));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero));
        return new AlertDeliveryJob(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<AlertDeliveryJob>.Instance);
    }

    [Fact]
    public async Task A_job_whose_tenure_refuses_the_send_ends_without_sending_and_leaves_the_row_claimed()
    {
        var job = Job();
        owner.Revoke();
        using var stop = new CancellationTokenSource();

        await job.RunAsync(owner, stop.Token).WaitAsync(TimeSpan.FromSeconds(30));

        await sink.DidNotReceiveWithAnyArgs().SendNotificationAsync(default!, default!, default!, default, default);
        await outbox.DidNotReceiveWithAnyArgs().MarkSentAsync(default, default, default);
        await outbox.DidNotReceiveWithAnyArgs().RescheduleAsync(default, default, default, default);
        await outbox.DidNotReceiveWithAnyArgs().MarkFailedAsync(default, default, default!, default);
    }

    [Fact]
    public async Task While_the_tenure_holds_the_job_sends_and_runs_on_until_stop()
    {
        var job = Job();
        using var stop = new CancellationTokenSource();

        var run = job.RunAsync(owner, stop.Token);
        await Spin.UntilAsync(() => sink.ReceivedCalls().Any(), TimeSpan.FromSeconds(30));

        await sink.Received().SendNotificationAsync("t", "m", "error", null, Arg.Any<CancellationToken>());
        run.IsCompleted.Should().BeFalse("the loop goes on to its next pass until the tenure ends");
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

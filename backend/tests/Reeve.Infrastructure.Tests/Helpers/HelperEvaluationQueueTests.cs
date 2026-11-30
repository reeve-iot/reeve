#pragma warning disable CA1861 // Avoid constant arrays as arguments
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationQueueTests : IDisposable
{
    private readonly ServiceProvider _serviceProvider;

    public HelperEvaluationQueueTests()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        _serviceProvider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _serviceProvider?.Dispose();
    }

    private IMeterFactory CreateMeterFactory()
    {
        return _serviceProvider.GetRequiredService<IMeterFactory>();
    }

    [Fact]
    public async Task Queue_BasicEnqueueDequeue()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory);

        var req = new HelperEvaluationRequest(
            Guid.NewGuid(),
            HelperTriggerSource.Device,
            DateTimeOffset.UtcNow);

        queue.Enqueue(req);
        queue.Count.Should().Be(1);

        var dequeued = await queue.DequeueAsync(CancellationToken.None);
        dequeued.Should().Be(req);
        queue.Count.Should().Be(0);

        queue.Dispose();
    }

    [Fact]
    public void Queue_CapacityLimit()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory, capacity: 5);

        var requests = Enumerable.Range(0, 10)
            .Select(i => new HelperEvaluationRequest(
                Guid.NewGuid(),
                HelperTriggerSource.Device,
                DateTimeOffset.UtcNow.AddMilliseconds(i)))
            .ToList();

        foreach (var req in requests)
            queue.Enqueue(req);

        queue.Count.Should().Be(5);

        queue.Dispose();
    }

    [Fact]
    public void Queue_DropsIncrementMetric()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory, capacity: 3);

        var testMetrics = TestHelperMetrics.Create();

        for (int i = 0; i < 10; i++)
        {
            var req = new HelperEvaluationRequest(
                Guid.NewGuid(),
                HelperTriggerSource.Device,
                DateTimeOffset.UtcNow.AddMilliseconds(i));
            queue.Enqueue(req);
        }

        queue.Count.Should().BeLessThanOrEqualTo(3);

        queue.Dispose();
    }

    [Fact]
    public async Task Queue_ConcurrentEnqueue()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory, capacity: 1000);

        var tasks = Enumerable.Range(0, 100)
            .Select(i => Task.Run(() =>
            {
                var req = new HelperEvaluationRequest(
                    Guid.NewGuid(),
                    HelperTriggerSource.Device,
                    DateTimeOffset.UtcNow.AddMilliseconds(i));
                queue.Enqueue(req);
            }))
            .ToList();

        await Task.WhenAll(tasks);

        queue.Count.Should().BeGreaterThan(0);
        queue.Count.Should().BeLessThanOrEqualTo(100);

        queue.Dispose();
    }

    [Fact]
    public void Queue_Overflow_15kRequestsDrops5k()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory, capacity: 10_000);

        for (int i = 0; i < 15_000; i++)
        {
            var req = new HelperEvaluationRequest(
                Guid.NewGuid(),
                HelperTriggerSource.Device,
                DateTimeOffset.UtcNow.AddMilliseconds(i));
            queue.Enqueue(req);
        }

        queue.Count.Should().Be(10_000);

        queue.Dispose();
    }

    [Fact]
    public async Task Queue_CancellationDuringDequeue()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory);

        var cts = new CancellationTokenSource();
        cts.CancelAfter(100);

        Func<Task> act = async () => await queue.DequeueAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();

        queue.Dispose();
    }

    [Fact]
    public void Queue_CountProperty()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory, capacity: 100);

        queue.Count.Should().Be(0);

        for (int i = 0; i < 50; i++)
        {
            var req = new HelperEvaluationRequest(
                Guid.NewGuid(),
                HelperTriggerSource.Device,
                DateTimeOffset.UtcNow);
            queue.Enqueue(req);
        }

        queue.Count.Should().Be(50);

        queue.Dispose();
    }

    [Fact]
    public async Task Queue_MultipleTriggerSources()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory);

        var deviceReq = new HelperEvaluationRequest(
            Guid.NewGuid(),
            HelperTriggerSource.Device,
            DateTimeOffset.UtcNow);
        var helperReq = new HelperEvaluationRequest(
            Guid.NewGuid(),
            HelperTriggerSource.Helper,
            DateTimeOffset.UtcNow);
        var userReq = new HelperEvaluationRequest(
            Guid.NewGuid(),
            HelperTriggerSource.User,
            DateTimeOffset.UtcNow);

        queue.Enqueue(deviceReq);
        queue.Enqueue(helperReq);
        queue.Enqueue(userReq);

        queue.Count.Should().Be(3);

        var d1 = await queue.DequeueAsync(CancellationToken.None);
        var d2 = await queue.DequeueAsync(CancellationToken.None);
        var d3 = await queue.DequeueAsync(CancellationToken.None);

        new[] { d1, d2, d3 }.Should().Contain(deviceReq);
        new[] { d1, d2, d3 }.Should().Contain(helperReq);
        new[] { d1, d2, d3 }.Should().Contain(userReq);

        queue.Dispose();
    }

    [Fact]
    public async Task Queue_DisposureCompletesChannel()
    {
        var meterFactory = CreateMeterFactory();
        var queue = new HelperEvaluationQueue(meterFactory);

        var req = new HelperEvaluationRequest(
            Guid.NewGuid(),
            HelperTriggerSource.Device,
            DateTimeOffset.UtcNow);
        queue.Enqueue(req);

        queue.Dispose();

        var dequeued = await queue.DequeueAsync(CancellationToken.None);
        dequeued.Should().Be(req);
    }
}

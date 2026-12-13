using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class ViewerNegotiationRecorderTests
{
    private static readonly ViewerNegotiationRecord Connected = new(
        new DateTimeOffset(2026, 10, 20, 9, 30, 0, TimeSpan.Zero), true, true, false, true, ViewerNetwork.Outside,
        ViewerNegotiationResult.Connected, ViewerIcePair.Stun, null);

    private sealed class CapturingLogger : ILogger<ViewerNegotiationRecorder>
    {
        public List<(LogLevel Level, Exception? Failure)> Entries { get; } = [];

        public TaskCompletionSource Logged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, exception));
            }

            Logged.TrySetResult();
        }
    }

    private sealed class Harness(ServiceProvider provider, MeterListener listener) : IDisposable
    {
        public required ViewerNegotiationRecorder Recorder { get; init; }

        public required List<string> Counted { get; init; }

        public required CapturingLogger Log { get; init; }

        public void Dispose()
        {
            listener.Dispose();
            provider.Dispose();
        }
    }

    private static Harness Over(IViewerNegotiationStore store)
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddScoped(_ => store);
        var provider = services.BuildServiceProvider();
        var meterFactory = provider.GetRequiredService<IMeterFactory>();
        var metrics = new MediaPlaneMetrics(meterFactory);

        var counted = new List<string>();
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == MediaPlaneMetrics.ViewerNegotiationsCounterName
                && ReferenceEquals(instrument.Meter.Scope, meterFactory))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            lock (counted)
            {
                counted.Add(value + ":" + string.Join(",", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}")));
            }
        });
        listener.Start();

        var log = new CapturingLogger();
        return new Harness(provider, listener)
        {
            Recorder = new ViewerNegotiationRecorder(provider.GetRequiredService<IServiceScopeFactory>(), metrics, log),
            Counted = counted,
            Log = log,
        };
    }

    [Fact]
    public async Task A_record_is_counted_by_its_classes_and_written_through_the_store()
    {
        var written = new TaskCompletionSource<ViewerNegotiationRecord>();
        var store = Substitute.For<IViewerNegotiationStore>();
        store.AddAsync(Arg.Do<ViewerNegotiationRecord>(written.SetResult), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        using var harness = Over(store);

        harness.Recorder.Record(Connected);

        (await written.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(Connected);
        harness.Counted.Should().ContainSingle().Which
            .Should().Be("1:result=connected,pair=stun,viewer_network=outside,plane_srflx=True");
    }

    [Fact]
    public async Task A_record_made_inside_a_scope_is_written_outside_that_scope()
    {
        var scopes = new AmbientClusterScopes();
        var scopeAtWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Substitute.For<IViewerNegotiationStore>();
        store.AddAsync(Arg.Any<ViewerNegotiationRecord>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                scopeAtWrite.TrySetResult(scopes.Current is not null);
                return Task.CompletedTask;
            });
        using var harness = Over(store);

        using (scopes.BeginUnitOfWork())
        {
            harness.Recorder.Record(Connected);
        }

        (await scopeAtWrite.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeFalse();
    }

    [Fact]
    public void A_failed_session_is_counted_under_pair_none()
    {
        using var harness = Over(Substitute.For<IViewerNegotiationStore>());

        harness.Recorder.Record(Connected with
        {
            Result = ViewerNegotiationResult.Unreported,
            Pair = null,
            ViewerNetwork = ViewerNetwork.Unknown,
            PlaneSrflx = false,
        });

        harness.Counted.Should().ContainSingle().Which
            .Should().Be("1:result=unreported,pair=none,viewer_network=unknown,plane_srflx=False");
    }

    [Fact]
    public async Task A_store_that_fails_costs_the_row_and_is_logged_as_a_warning()
    {
        var store = Substitute.For<IViewerNegotiationStore>();
        store.AddAsync(Arg.Any<ViewerNegotiationRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("database is away")));
        using var harness = Over(store);

        harness.Recorder.Record(Connected);
        await harness.Log.Logged.Task.WaitAsync(TimeSpan.FromSeconds(10));

        harness.Log.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, Exception? Failure)>(
            entry => entry.Level == LogLevel.Warning && entry.Failure is InvalidOperationException);
        harness.Counted.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_row_that_loses_the_race_with_shutdown_is_only_a_debug_entry()
    {
        var store = Substitute.For<IViewerNegotiationStore>();
        store.AddAsync(Arg.Any<ViewerNegotiationRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ObjectDisposedException("ReeveDbContext")));
        using var harness = Over(store);

        harness.Recorder.Record(Connected);
        await harness.Log.Logged.Task.WaitAsync(TimeSpan.FromSeconds(10));

        harness.Log.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
    }
}

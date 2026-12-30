using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class SessionDiscoveryCandidateProviderTests : IAsyncDisposable
{
    private readonly CountingTime time = new();
    private readonly RecordingDiscoveryCandidates candidates = new();
    private readonly CapturingLogger log = new();
    private readonly ServiceProvider services;
    private readonly SessionDiscoveryCandidateProvider provider;

    public SessionDiscoveryCandidateProviderTests()
    {
        services = new ServiceCollection()
            .AddSingleton(new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])))
            .AddSingleton(candidates.Cluster)
            .AddScoped<DiscoveryCandidateWriter>()
            .BuildServiceProvider();
        provider = new SessionDiscoveryCandidateProvider(services.GetRequiredService<IServiceScopeFactory>(), time, log);
    }

    public async ValueTask DisposeAsync()
    {
        TheDatabaseIsBack();
        await provider.StopAsync(CancellationToken.None);
        provider.Dispose();
        await services.DisposeAsync();
    }

    [Fact]
    public async Task What_the_sessions_report_is_written_within_the_interval_without_a_scan()
    {
        await StartAsync();
        provider.TryEnqueue(Envelope("dev-1", new Dictionary<string, object?> { ["rssi"] = -71, ["name"] = "Flower care" }))
            .Should().BeTrue();

        time.Advance(SessionDiscoveryCandidateProvider.WriteInterval);

        await UntilStoredAsync("dev-1");
        Metadata("dev-1").Should().Contain("-71").And.Contain("Flower care");
    }

    [Fact]
    public async Task Candidates_that_could_not_be_written_wait_for_the_next_write()
    {
        await StartAsync();
        candidates.Answer = _ => throw new InvalidOperationException("the database is away");
        provider.TryEnqueue(Envelope("dev-1"));
        time.Advance(SessionDiscoveryCandidateProvider.WriteInterval);
        await CountingTime.UntilAsync(() => log.Warnings.Count == 1, "the failed write is logged");

        TheDatabaseIsBack();
        time.Advance(SessionDiscoveryCandidateProvider.WriteInterval);

        await UntilStoredAsync("dev-1");
    }

    [Fact]
    public async Task A_stopping_replica_writes_what_is_still_waiting()
    {
        await StartAsync();
        provider.TryEnqueue(Envelope("dev-1"));

        await provider.StopAsync(CancellationToken.None);

        Stored().Should().BeEquivalentTo("dev-1");
    }

    [Fact]
    public async Task A_written_candidate_is_not_written_again_until_it_is_reported_again()
    {
        provider.TryEnqueue(Envelope("dev-1"));
        await provider.StopAsync(CancellationToken.None);
        candidates.Forget();

        await provider.StopAsync(CancellationToken.None);
        Stored().Should().BeEmpty();

        provider.TryEnqueue(Envelope("dev-1"));
        await provider.StopAsync(CancellationToken.None);
        Stored().Should().BeEquivalentTo("dev-1");
    }

    [Fact]
    public async Task Repeated_announcements_of_one_candidate_take_one_slot_and_keep_the_latest()
    {
        for (var i = 0; i < 1500; i++)
        {
            provider.TryEnqueue(Envelope("chatty", new Dictionary<string, object?> { ["rssi"] = i })).Should().BeTrue();
        }

        provider.TryEnqueue(Envelope("quiet")).Should().BeTrue();
        await provider.StopAsync(CancellationToken.None);

        Stored().Should().BeEquivalentTo("chatty", "quiet");
        Metadata("chatty").Should().Contain("1499");
    }

    [Fact]
    public async Task A_full_queue_refuses_a_new_candidate_keeps_the_waiting_ones_and_warns_at_the_next_write()
    {
        for (var i = 0; i < 1000; i++)
        {
            provider.TryEnqueue(Envelope($"dev-{i}")).Should().BeTrue();
        }

        provider.TryEnqueue(Envelope("one-too-many")).Should().BeFalse();
        provider.TryEnqueue(Envelope("dev-0")).Should().BeTrue("a waiting candidate is refreshed, not refused");
        await provider.StopAsync(CancellationToken.None);

        Stored().Should().HaveCount(1000).And.Contain("dev-0");
        log.Warnings.Should().ContainSingle();
        provider.TryEnqueue(Envelope("one-too-many")).Should().BeTrue("the write made room");
    }

    [Fact]
    public void An_unknown_type_is_rejected_and_not_enqueued() =>
        provider.TryEnqueue(new DiscoveryCandidateEnvelope("notreal", "dev-x", new Dictionary<string, object?>(), DateTimeOffset.UnixEpoch))
            .Should().BeFalse();

    [Fact]
    public void An_empty_identifier_is_rejected() => provider.TryEnqueue(Envelope("   ")).Should().BeFalse();

    private static DiscoveryCandidateEnvelope Envelope(string identifier, IReadOnlyDictionary<string, object?>? metadata = null) =>
        new("ble", identifier, metadata ?? new Dictionary<string, object?>(), DateTimeOffset.UnixEpoch);

    private async Task StartAsync()
    {
        await provider.StartAsync(CancellationToken.None);
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the write timer runs");
    }

    private Task UntilStoredAsync(string identifier) =>
        CountingTime.UntilAsync(() => Stored().Contains(identifier), "the waiting candidate is written");

    private List<string> Stored() => [.. candidates.Seen.Select(sighting => sighting.Identifier)];

    private string Metadata(string identifier) =>
        candidates.Seen.Single(sighting => sighting.Identifier == identifier).MetadataJson;

    private void TheDatabaseIsBack() => candidates.Answer = _ => new SightingsOutcome(0, null);

    private sealed class CapturingLogger : ILogger<SessionDiscoveryCandidateProvider>
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}

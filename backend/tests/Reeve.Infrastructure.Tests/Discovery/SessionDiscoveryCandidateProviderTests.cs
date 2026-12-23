using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using CandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class SessionDiscoveryCandidateProviderTests : IAsyncDisposable
{
    private readonly CountingTime time = new();
    private readonly InMemoryObjectStorageBackend store = new();
    private readonly SaveFault fault = new();
    private readonly CapturingLogger log = new();
    private readonly ServiceProvider services;
    private readonly SessionDiscoveryCandidateProvider provider;

    public SessionDiscoveryCandidateProviderTests()
    {
        var database = Guid.NewGuid().ToString("N");
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database).AddInterceptors(fault))
            .AddKeyedSingleton<IObjectStorage>(
                "core:discovery", (_, _) => TestObjectStorageHelpers.CreateProvider(store).ForCore("discovery"))
            .AddSingleton(new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])))
            .AddSingleton(Substitute.For<IAuditWriter>())
            .AddSingleton(Options.Create(new DiscoveryOptions()))
            .AddSingleton(TestDomainMetrics.Create())
            .AddSingleton(Substitute.For<ISystemClock>())
            .AddSingleton<ILogger<DiscoveryCandidateWriter>>(NullLogger<DiscoveryCandidateWriter>.Instance)
            .AddScoped<DiscoveryCandidateWriter>()
            .BuildServiceProvider();
        provider = new SessionDiscoveryCandidateProvider(services.GetRequiredService<IServiceScopeFactory>(), time, log);
    }

    public async ValueTask DisposeAsync()
    {
        fault.Active = false;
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
        (await MetadataAsync("dev-1")).Should().Contain("-71").And.Contain("Flower care");
    }

    [Fact]
    public async Task Candidates_that_could_not_be_written_wait_for_the_next_write()
    {
        await StartAsync();
        fault.Active = true;
        provider.TryEnqueue(Envelope("dev-1"));
        time.Advance(SessionDiscoveryCandidateProvider.WriteInterval);
        await CountingTime.UntilAsync(() => log.Warnings.Count == 1, "the failed write is logged");

        fault.Active = false;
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
        await RemoveRowsAsync();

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
        (await MetadataAsync("chatty")).Should().Contain("1499");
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

    private List<string> Stored()
    {
        using var scope = services.CreateScope();
        return [.. scope.ServiceProvider.GetRequiredService<ReeveDbContext>()
            .DiscoveredCandidates.AsNoTracking().Select(row => row.Identifier)];
    }

    private async Task RemoveRowsAsync()
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.RemoveRange(db.DiscoveredCandidates);
        await db.SaveChangesAsync();
    }

    private async Task<string> MetadataAsync(string identifier)
    {
        var bytes = await services.GetRequiredKeyedService<IObjectStorage>("core:discovery")
            .GetBytesAsync(CandidateEntity.MetadataKey("ble", identifier), CancellationToken.None);
        return Encoding.UTF8.GetString(bytes!);
    }

    private sealed class SaveFault : SaveChangesInterceptor
    {
        public bool Active { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Active ? throw new DbUpdateException("the database is away") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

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

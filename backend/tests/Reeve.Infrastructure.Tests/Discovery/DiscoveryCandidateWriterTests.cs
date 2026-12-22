using System.Diagnostics.Metrics;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using CandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryCandidateWriterTests
{
    private const int TtlMinutes = 120;

    private sealed class MutableClock(DateTimeOffset start) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = start;
    }

    private sealed class CountingBackend(IObjectStorageBackend inner) : IObjectStorageBackend
    {
        public int Writes { get; set; }
        public string Name => inner.Name;
        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;
        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) => inner.GetMetadataAsync(ns, key, ct);
        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) => inner.OpenReadAsync(ns, key, ct);
        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            Writes++;
            return inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Saves { get; set; }
        public string? FailWhileTracking { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves++;
            if (FailWhileTracking is not null && eventData.Context!.ChangeTracker.Entries<CandidateEntity>()
                    .Any(e => e.State == EntityState.Added && e.Entity.Identifier == FailWhileTracking))
            {
                throw new DbUpdateException("simulated unique violation");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ErrorLog : ILogger<DiscoveryCandidateWriter>
    {
        public List<Exception> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && exception is not null) Errors.Add(exception);
        }
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters) meter.Dispose();
        }
    }

    private sealed class Rig
    {
        public required Func<IServiceProvider, DiscoveryCandidateWriter> CreateWriter { get; init; }
        public List<DiscoveredCandidate> Candidates { get; } = [];
        public required MutableClock Clock { get; init; }
        public required CountingBackend Backend { get; init; }
        public required InMemoryObjectStorageBackend Store { get; init; }
        public required SaveCounter Saves { get; init; }
        public required IAuditWriter Audit { get; init; }
        public required ErrorLog Log { get; init; }
        public required IServiceProvider Services { get; init; }

        public async Task<int> WriteAsync()
        {
            using var scope = Services.CreateScope();
            return await CreateWriter(scope.ServiceProvider).WriteAsync(Candidates, CancellationToken.None);
        }

        public int DetectedAudits => Audit.ReceivedCalls()
            .Count(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync)
                && ((AuditEntry)c.GetArguments()[0]!).Action == "discovery.candidate.detected");

        public async Task<CandidateEntity> RowAsync(string identifier)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return await db.DiscoveredCandidates.AsNoTracking().SingleAsync(c => c.Identifier == identifier);
        }

        public async Task<int> CountRowsAsync(string identifier)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return await db.DiscoveredCandidates.AsNoTracking().CountAsync(c => c.Identifier == identifier);
        }

        public byte[]? StoredMetadata(string identifier) =>
            Store.OpenReadAsync("core:discovery", CandidateEntity.MetadataKey("test", identifier), CancellationToken.None)
                .GetAwaiter().GetResult() is { } stream ? ReadAll(stream) : null;

        private static byte[] ReadAll(Stream stream)
        {
            using var ms = new MemoryStream();
            using (stream) stream.CopyTo(ms);
            return ms.ToArray();
        }
    }

    private static Rig BuildRig(DateTimeOffset start, int ttlMinutes = TtlMinutes)
    {
        var clock = new MutableClock(start);
        var store = new InMemoryObjectStorageBackend();
        var backend = new CountingBackend(store);
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        var saves = new SaveCounter();
        var audit = Substitute.For<IAuditWriter>();
        var dbName = Guid.NewGuid().ToString("N");

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase(dbName).AddInterceptors(saves));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(audit);
        var sp = services.BuildServiceProvider();

        var log = new ErrorLog();
        var registry = new PluginRegistry(
            factories: new Dictionary<string, IPluginFactory>(),
            matcherIndex: new DiscoveryMatcherIndex(Array.Empty<DiscoveryMatcher>()));
        return new Rig
        {
            CreateWriter = scoped => new DiscoveryCandidateWriter(
                scoped.GetRequiredService<ReeveDbContext>(),
                provider.ForCore("discovery"),
                registry,
                audit,
                Options.Create(new DiscoveryOptions { CandidateTtlMinutes = ttlMinutes }),
                new DomainMetrics(new NoOpMeterFactory()),
                clock,
                log),
            Clock = clock, Backend = backend, Store = store, Saves = saves, Audit = audit, Log = log, Services = sp,
        };
    }

    private static DiscoveredCandidate Candidate(
        string identifier, string host = "10.0.0.5")
    {
        var metadata = new Dictionary<string, object?> { ["host"] = host, ["port"] = 8080 };
        return new DiscoveredCandidate("test", identifier, null, metadata);
    }

    private static readonly DateTimeOffset Start = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task First_scan_persists_a_new_candidate_with_one_put_one_save_and_ttl_expiry()
    {
        var start = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);
        var rig = BuildRig(start);
        rig.Candidates.Add(Candidate("a"));

        await rig.WriteAsync();

        rig.Backend.Writes.Should().Be(1);
        rig.Saves.Saves.Should().Be(1);
        var row = await rig.RowAsync("a");
        row.FirstSeenUtc.Should().Be(start);
        row.ExpiresAtUtc.Should().Be(start.AddMinutes(TtlMinutes));
    }

    [Fact]
    public async Task Candidate_not_seen_again_keeps_the_expiry_it_was_given()
    {
        var start = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);
        var rig = BuildRig(start, ttlMinutes: 17);
        rig.Candidates.Add(Candidate("a"));
        await rig.WriteAsync();

        rig.Candidates[0] = Candidate("b");
        rig.Clock.UtcNow = start.AddMinutes(10);
        await rig.WriteAsync();

        var unseen = await rig.RowAsync("a");
        unseen.LastSeenUtc.Should().Be(start);
        unseen.ExpiresAtUtc.Should().Be(start.AddMinutes(17));
        (await rig.RowAsync("b")).ExpiresAtUtc.Should().Be(start.AddMinutes(27));
    }

    [Fact]
    public async Task The_same_device_twice_in_one_batch_is_one_row_and_one_device()
    {
        var rig = BuildRig(Start);
        rig.Candidates.Add(Candidate("a", host: "10.0.0.5"));
        rig.Candidates.Add(Candidate("a", host: "10.0.0.9"));

        (await rig.WriteAsync()).Should().Be(1);

        (await rig.CountRowsAsync("a")).Should().Be(1);
        Encoding.UTF8.GetString(rig.StoredMetadata("a")!).Should().Contain("10.0.0.9");
        rig.DetectedAudits.Should().Be(1);
    }

    [Fact]
    public async Task A_write_that_saves_nothing_at_all_fails_and_audits_nothing()
    {
        var rig = BuildRig(Start);
        rig.Saves.FailWhileTracking = "a";
        rig.Candidates.Add(Candidate("a"));

        var write = () => rig.WriteAsync();

        await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("*simulated unique violation");
        rig.DetectedAudits.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_insert_does_not_stop_a_later_candidate_from_being_persisted()
    {
        var rig = BuildRig(Start);
        rig.Saves.FailWhileTracking = "a";
        rig.Candidates.Add(Candidate("a"));
        rig.Candidates.Add(Candidate("b"));

        await rig.WriteAsync();

        rig.Log.Errors.Should().ContainSingle();
        (await rig.RowAsync("b")).Identifier.Should().Be("b");
        (await rig.CountRowsAsync("a")).Should().Be(0, "a candidate whose save failed must not be retried by the next one");
    }
}

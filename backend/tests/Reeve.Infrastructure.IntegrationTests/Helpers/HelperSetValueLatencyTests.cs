#pragma warning disable CA1861 // Avoid constant arrays as arguments
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperSetValueLatencyTests
{
    private const int TotalIterations = 200;
    private const int WarmupIterations = 50;
    private const int MeasuredIterations = TotalIterations - WarmupIterations;
    private const int StrictP50BudgetMs = 30;
    private const int OriginalP50BudgetMs = 50;

    [PerformanceFact]
    [Trait("Category", "perf")]
    public async Task SetValueAsync_p50_latency_strict_under_30_ms_over_150_samples()
    {
        var harness = await PerfHarness.CreateAsync(
            nameof(SetValueAsync_p50_latency_strict_under_30_ms_over_150_samples));

        var samples = new List<double>(MeasuredIterations);
        var sw = new Stopwatch();
        var totalWatch = Stopwatch.StartNew();

        for (int i = 0; i < TotalIterations; i++)
        {
            var nextValue = (i % 2 == 0) ? "true" : "false";
            sw.Restart();
            await harness.Service.SetValueAsync(harness.HelperId, nextValue, CancellationToken.None);
            sw.Stop();

            if (i >= WarmupIterations)
                samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        totalWatch.Stop();

        samples.Sort();
        var p50 = samples[samples.Count / 2];
        var min = samples[0];
        var max = samples[^1];
        var mean = samples.Average();

        Console.WriteLine(
            $"[HelperSetValueLatencyTests/strict30ms] iterations={TotalIterations} " +
            $"warmup={WarmupIterations} measured={samples.Count} " +
            $"p50={p50:F2}ms min={min:F2}ms max={max:F2}ms mean={mean:F2}ms " +
            $"total_wallclock={totalWatch.Elapsed.TotalSeconds:F2}s");

        p50.Should().BeLessThanOrEqualTo(StrictP50BudgetMs,
            $"early-warning bound (3× margin under {OriginalP50BudgetMs} ms SLO); " +
            $"observed p50={p50:F2}ms over {samples.Count} samples (min={min:F2}ms, max={max:F2}ms, mean={mean:F2}ms). " +
            "If this fails but the 50 ms test still passes, file a perf-drift bug rather than relaxing the bound.");

        totalWatch.Elapsed.TotalSeconds.Should().BeLessThan(20,
            "DoD-3 caps the benchmark wall-clock at 20 s.");
    }

    [Fact]
    public async Task SetValueAsync_alternation_mutates_row_value_and_updated_at()
    {
        var harness = await PerfHarness.CreateAsync(
            nameof(SetValueAsync_alternation_mutates_row_value_and_updated_at));

        var initial = await ReadRowAsync(harness, harness.HelperId);
        initial.ValueJson.Should().Be("false", "CreateAsync seeded the helper with ValueJson=\"false\".");

        harness.Clock.UtcNow = harness.Clock.UtcNow.AddSeconds(1);
        await harness.Service.SetValueAsync(harness.HelperId, "true", CancellationToken.None);
        var afterTrue = await ReadRowAsync(harness, harness.HelperId);

        afterTrue.ValueJson.Should().Be("true", "SetValueAsync(\"true\") must persist ValueJson=\"true\".");
        afterTrue.UpdatedAtUtc.Should().BeAfter(initial.UpdatedAtUtc,
            "UpdatedAtUtc must advance on every write (the benchmark depends on this being a real I/O round-trip).");

        harness.Clock.UtcNow = harness.Clock.UtcNow.AddSeconds(1);
        await harness.Service.SetValueAsync(harness.HelperId, "false", CancellationToken.None);
        var afterFalse = await ReadRowAsync(harness, harness.HelperId);

        afterFalse.ValueJson.Should().Be("false", "alternation must also flow back to false.");
        afterFalse.UpdatedAtUtc.Should().BeAfter(afterTrue.UpdatedAtUtc,
            "consecutive writes must each advance UpdatedAtUtc — no second call coalesced into a no-op.");
    }

    [Fact(Skip = "diagnostic only — unskip locally to verify the p50 ≤ 50 ms assertion actually fails when latency exceeds the budget; not for CI")]
    [Trait("Category", "perf")]
    public async Task DELIBERATELY_FAILING_with_injected_delay_proves_50_ms_assertion_is_load_bearing()
    {
        var harness = await PerfHarness.CreateAsync(
            nameof(DELIBERATELY_FAILING_with_injected_delay_proves_50_ms_assertion_is_load_bearing));

        var samples = new List<double>(MeasuredIterations);
        var sw = new Stopwatch();

        for (int i = 0; i < TotalIterations; i++)
        {
            var nextValue = (i % 2 == 0) ? "true" : "false";
            sw.Restart();
            await Task.Delay(80);
            await harness.Service.SetValueAsync(harness.HelperId, nextValue, CancellationToken.None);
            sw.Stop();

            if (i >= WarmupIterations)
                samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        var p50 = samples[samples.Count / 2];

        p50.Should().BeLessThanOrEqualTo(OriginalP50BudgetMs,
            $"with an injected 80 ms delay this assertion MUST fail to prove " +
            $"the production assertion is load-bearing. observed p50={p50:F2}ms.");
    }

    private static async Task<(string ValueJson, DateTimeOffset UpdatedAtUtc)> ReadRowAsync(
        PerfHarness harness, Guid helperId)
    {
        await using var probeContext = new ReeveDbContext(harness.DbOptions);
        var row = await probeContext.Helpers
            .AsNoTracking()
            .SingleAsync(h => h.Id == helperId);
        return (row.ValueJson, row.UpdatedAtUtc);
    }

    private sealed class PerfHarness : IAsyncDisposable
    {
        public required HelperService Service { get; init; }
        public required Guid HelperId { get; init; }
        public required TestClock Clock { get; init; }
        public required DbContextOptions<ReeveDbContext> DbOptions { get; init; }

        public static async Task<PerfHarness> CreateAsync(string databaseName)
        {
            await using var seedContext = await TestDbContextFactory.CreateAsync(databaseName);

            var dbName = seedContext.Database.GetDbConnection().Database!;
            var connectionString =
                $"Host={TestDbContextFactory.PostgresHost};" +
                $"Port={TestDbContextFactory.PostgresPort};" +
                $"Database={dbName};Username=reeve;Password=reeve;" +
                "Include Error Detail=true;Pooling=false;Command Timeout=120";

            var scopeFactory = new FreshContextScopeFactory(connectionString);
            var clock = new TestClock(new DateTimeOffset(2026, 5, 22, 10, 0, 0, TimeSpan.Zero));
            var stateFeed = new InfrastructureDeviceStateFeed(
                NullLogger<InfrastructureDeviceStateFeed>.Instance);
            var options = Options.Create(new HelpersOptions { MaxHelpers = 500 });

            var service = new HelperService(
                scopeFactory,
                stateFeed,
                clock,
                options,
                NullLogger<HelperService>.Instance,
                NullLogger<HelperCoalescer>.Instance,
                ExpressionDependencyWalker.Instance,
                new NoOpHelperEvaluationQueue(),
                new HelperTypedTreeCache(),
                HomeConfigs.Default);

            var userId = Guid.NewGuid();
            await seedContext.SeedUserAsync(userId);

            var created = await service.CreateAsync(
                new HelperCreateInput(
                    Guid.NewGuid(),
                    HelperType.Boolean,
                    "latency_probe",
                    "Latency Probe",
                    "false",
                    "{}",
                    null,
                    userId),
                CancellationToken.None);

            var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(connectionString)
                .Options;

            return new PerfHarness
            {
                Service = service,
                HelperId = created.Id,
                Clock = clock,
                DbOptions = dbOptions,
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
        }
    }

    private sealed class FreshContextScopeFactory(string connectionString) : IServiceScopeFactory
    {
        private readonly string _connectionString = connectionString;

        public IServiceScope CreateScope()
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(_connectionString)
                .Options;
            var context = new ReeveDbContext(options);
            return new SingleContextScope(context);
        }
    }

    private sealed class SingleContextScope(ReeveDbContext context) : IServiceScope, IServiceProvider
    {
        private readonly ReeveDbContext _context = context;

        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType) =>
            serviceType == typeof(ReeveDbContext) ? _context : null;

        public void Dispose() => _context.Dispose();
    }
}

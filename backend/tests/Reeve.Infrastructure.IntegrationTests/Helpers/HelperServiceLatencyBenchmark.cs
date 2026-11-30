#pragma warning disable CA1861 // Avoid constant arrays as arguments
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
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
[Trait("Category", "perf")]
public sealed class HelperServiceLatencyBenchmark
{
    private const int TotalIterations = 200;
    private const int WarmupIterations = 50;
    private const int MeasuredIterations = TotalIterations - WarmupIterations;
    private const int P50LatencyBudgetMs = 50;

    [PerformanceFact]
    public async Task SetValueAsync_p50_latency_under_50_ms_over_150_samples()
    {
        await using var seedContext = await TestDbContextFactory.CreateAsync(
            nameof(SetValueAsync_p50_latency_under_50_ms_over_150_samples));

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

        await using var service = new HelperService(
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

        var samples = new List<double>(MeasuredIterations);
        var sw = new Stopwatch();
        var totalWatch = Stopwatch.StartNew();

        for (int i = 0; i < TotalIterations; i++)
        {
            var nextValue = (i % 2 == 0) ? "true" : "false";

            sw.Restart();
            await service.SetValueAsync(created.Id, nextValue, CancellationToken.None);
            sw.Stop();

            if (i >= WarmupIterations)
            {
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }
        }

        totalWatch.Stop();

        samples.Sort();
        var p50Ms = samples[samples.Count / 2];
        var minMs = samples[0];
        var maxMs = samples[^1];
        var meanMs = samples.Average();

        Console.WriteLine(
            $"[HelperServiceLatencyBenchmark] db={dbName} iterations={TotalIterations} " +
            $"warmup={WarmupIterations} measured={samples.Count} " +
            $"p50={p50Ms:F2}ms min={minMs:F2}ms max={maxMs:F2}ms mean={meanMs:F2}ms " +
            $"total_wallclock={totalWatch.Elapsed.TotalSeconds:F2}s");

        p50Ms.Should().BeLessThanOrEqualTo(P50LatencyBudgetMs,
            $"SetValueAsync p50 must be ≤ {P50LatencyBudgetMs} ms against real PostgreSQL; " +
            $"observed p50={p50Ms:F2}ms over {samples.Count} samples (min={minMs:F2}ms, max={maxMs:F2}ms, mean={meanMs:F2}ms). " +
            "If this fails, file a perf bug — DO NOT relax the assertion.");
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

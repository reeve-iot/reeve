using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationWorkerGenerationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-18T10:00:00Z");

    private readonly SwitchablePhase _phase = new();
    private readonly string _databaseName = Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_replica_that_does_not_serve_drops_the_request_before_opening_a_scope()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var worker = Worker(scopes, HelperWorkerTestGraphs.Empty(new TestClock(Now), Substitute.For<IHelperEvaluationQueue>()));
        var request = new HelperEvaluationRequest(Guid.NewGuid(), HelperTriggerSource.Device, Now);

        _phase.Current = ReplicaPhase.Loading;
        await worker.ProcessRequestForTestAsync(request, CancellationToken.None);
        scopes.DidNotReceive().CreateScope();
        worker.GetEvaluationsForHelper(request.HelperId).Should().Be(0);
    }

    [Fact]
    public async Task A_serving_replica_pins_and_evaluates_the_request()
    {
        var scopes = Services();
        var worker = Worker(scopes.GetRequiredService<IServiceScopeFactory>(), HelperWorkerTestGraphs.Empty(new TestClock(Now), Substitute.For<IHelperEvaluationQueue>()));
        var id = await SeedAsync("${helper.current}");

        await worker.ProcessRequestForTestAsync(new HelperEvaluationRequest(id, HelperTriggerSource.Device, Now), CancellationToken.None);

        worker.GetEvaluationsForHelper(id).Should().Be(1);
        (await ReadAsync(id)).ValueJson.Should().Be("7");
    }

    [Fact]
    public async Task Evaluation_uses_the_expression_keys_from_the_row_it_reads()
    {
        var resolver = new RecordingResolver();
        var services = Services(resolver);
        var id = await SeedAsync("${helper.current}");
        var store = new FakeGenerationStore();
        HelperWorkerTestGraphs.Publish(store, (id, "derived", new[] { "helper:older" }));
        var view = HelperWorkerTestGraphs.View(store, new TestClock(Now), Substitute.For<IHelperEvaluationQueue>());
        var worker = Worker(services.GetRequiredService<IServiceScopeFactory>(), view);

        await worker.ProcessRequestForTestAsync(new HelperEvaluationRequest(id, HelperTriggerSource.Device, Now), CancellationToken.None);

        resolver.ReadKeys.Should().Contain("current").And.NotContain("older");
        (await ReadAsync(id)).ValueJson.Should().Be("7");
    }

    private ServiceProvider Services(IHelperResolver? resolver = null) => new ServiceCollection()
        .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
        .AddSingleton<IHelperResolver>(resolver ?? new RecordingResolver())
        .BuildServiceProvider();

    private async Task<Guid> SeedAsync(string body)
    {
        var id = Guid.NewGuid();
        await using var db = Open();
        var helper = new Helper(id, HelperType.ExpressionDerived, "derived", "derived", "null", "{}", null, Guid.NewGuid(), Now,
            resultType: "Number");
        helper.SetExpression(body, 0, Now);
        db.Helpers.Add(helper);
        await db.SaveChangesAsync();
        return id;
    }

    private ReeveDbContext Open() => new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);

    private async Task<Helper> ReadAsync(Guid id)
    {
        await using var db = Open();
        return await db.Helpers.AsNoTracking().SingleAsync(helper => helper.Id == id);
    }

    private HelperEvaluationWorker Worker(IServiceScopeFactory scopes, HelperGraphView view) => new(
        Substitute.For<IHelperEvaluationQueue>(),
        scopes,
        new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
        new TestClock(Now),
        Options.Create(new HelpersOptions()),
        new InlineConfigActionRunner(),
        view,
        _phase,
        new HelperTypedTreeCache(),
        HomeConfigs.Default,
        NullLogger<HelperEvaluationWorker>.Instance);

    private sealed class SwitchablePhase : IReplicaPhase
    {
        public ReplicaPhase Current { get; set; } = ReplicaPhase.Serving;
        public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingResolver : IHelperResolver
    {
        public List<string> ReadKeys { get; } = [];

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            ReadKeys.AddRange(paths.Select(path => path.ToString()));
            return ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(
                paths.ToDictionary(path => path, _ => (object?)7d));
        }
    }
}

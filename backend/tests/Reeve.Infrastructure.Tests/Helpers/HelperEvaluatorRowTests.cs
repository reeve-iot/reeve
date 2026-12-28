using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluatorRowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-18T10:00:00Z");

    private readonly InfrastructureDeviceStateFeed _feed = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
    private readonly string _databaseName = Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_request_is_evaluated_and_its_value_stored()
    {
        var scopes = Services();
        var evaluator = Evaluator(scopes.GetRequiredService<IServiceScopeFactory>(), HelperTestGraphs.Empty());
        var id = await SeedAsync("${helper.current}");

        await evaluator.EvaluateAsync(id, CancellationToken.None);

        (await ReadAsync(id)).ValueJson.Should().Be("7");
    }

    [Fact]
    public async Task Evaluation_uses_the_expression_keys_from_the_row_it_reads()
    {
        var resolver = new RecordingResolver();
        var services = Services(resolver);
        var id = await SeedAsync("${helper.current}");
        var (graphs, _) = HelperTestGraphs.WithHelpers(
            (id, "derived", ["helper:older"]));
        var evaluator = Evaluator(services.GetRequiredService<IServiceScopeFactory>(), graphs);

        await evaluator.EvaluateAsync(id, CancellationToken.None);

        resolver.ReadKeys.Should().Contain("current").And.NotContain("older");
        (await ReadAsync(id)).ValueJson.Should().Be("7");
    }

    [Fact]
    public async Task A_helper_that_is_deleted_during_its_evaluation_stays_deleted()
    {
        var id = await SeedAsync("${helper.current}");
        var services = Services(new RecordingResolver { Reading = () => DeleteAsync(id) });
        var evaluator = Evaluator(services.GetRequiredService<IServiceScopeFactory>(), HelperTestGraphs.Empty());
        var announced = 0;
        _feed.Subscribe((_, _) =>
        {
            announced++;
            return Task.CompletedTask;
        });

        await evaluator.EvaluateAsync(id, CancellationToken.None);

        announced.Should().Be(0);
        await using var db = Open();
        (await db.Helpers.AnyAsync(helper => helper.Id == id)).Should().BeFalse();
    }

    [Fact]
    public async Task No_more_helpers_than_configured_are_evaluated_at_once()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var services = Services(new RecordingResolver
        {
            Reading = () =>
            {
                Interlocked.Increment(ref running);
                return gate.Task;
            },
        });
        var evaluator = Evaluator(
            services.GetRequiredService<IServiceScopeFactory>(), HelperTestGraphs.Empty(), new HelpersOptions { WorkerMaxParallel = 2 });
        var ids = new List<Guid>();
        for (var index = 0; index < 4; index++) ids.Add(await SeedAsync("${helper.current}"));

        var evaluations = ids.Select(id => evaluator.EvaluateAsync(id, CancellationToken.None)).ToArray();

        await Spin.UntilAsync(() => Volatile.Read(ref running) == 2);
        evaluations.Should().OnlyContain(evaluation => !evaluation.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(evaluations);
        running.Should().Be(4);
    }

    [Fact]
    public async Task A_helper_evaluated_on_a_lagging_view_is_requested_again_when_the_view_reloads()
    {
        var deviceId = Guid.NewGuid();
        await using (var db = Open())
        {
            var source = new DeviceSource(Guid.NewGuid(), "ext-kitchen", "Sensor", "1.0", Now);
            db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "pantry", null, source, Now));
            db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, JsonDocument.Parse("""{"v":1}"""), Now, Now));
            await db.SaveChangesAsync();
        }

        var id = await SeedAsync("""jsonPath(${deviceRaw.kitchen}, "$.v", "Number")""");
        var services = Services();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var view = new FakeConfigView<DeviceState>(
            DeviceState.Load([new DeviceRow(deviceId, "kitchen", "Sensor", null, [])]));
        var requests = new RecordingHelperRequests();
        var graphs = new HelperGraphs(
            new FakeConfigView<HelperState>(HelperTestGraphs.StateOf((id, "derived", ["deviceRaw:kitchen"]))),
            view, requests, NullLogger<HelperGraphs>.Instance);
        var clock = new TestClock(Now);
        var evaluator = new HelperEvaluator(
            scopes,
            _feed,
            clock,
            Options.Create(new HelpersOptions()),
            graphs,
            new HelperTypedTreeCache(),
            new HelperEvaluationContextBuilder(
                clock, HomeConfigs.Default, view, HelperContexts.IngestViews(scopes, clock), new FakeLiveDeviceStates(scopes)),
            NullLogger<HelperEvaluator>.Instance);

        await evaluator.EvaluateAsync(id, CancellationToken.None);

        var lagging = await ReadAsync(id);
        lagging.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.Ok, lagging.LastEvaluationDetail);
        lagging.ValueJson.Should().Be("1");
        requests.Requested.Should().BeEmpty();

        view.Publish(DeviceState.Load([new DeviceRow(deviceId, "pantry", "Sensor", null, [])]));

        requests.Requested.Should().Equal(id);
        await evaluator.EvaluateAsync(id, CancellationToken.None);
        (await ReadAsync(id)).LastEvaluationStatus.Should().Be(HelperEvaluationStatus.UnresolvedReference);
    }

    private async Task DeleteAsync(Guid id)
    {
        await using var db = Open();
        db.Helpers.Remove(await db.Helpers.SingleAsync(helper => helper.Id == id));
        await db.SaveChangesAsync();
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

    private HelperEvaluator Evaluator(IServiceScopeFactory scopes, HelperGraphs graphs, HelpersOptions? options = null) => new(
        scopes,
        _feed,
        new TestClock(Now),
        Options.Create(options ?? new HelpersOptions()),
        graphs,
        new HelperTypedTreeCache(),
        HelperContexts.Builder(scopes, new TestClock(Now), HomeConfigs.Default),
        NullLogger<HelperEvaluator>.Instance);

    private sealed class RecordingResolver : IHelperResolver
    {
        public List<string> ReadKeys { get; } = [];

        public Func<Task> Reading { get; init; } = () => Task.CompletedTask;

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number")));

        public async ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            lock (ReadKeys)
            {
                ReadKeys.AddRange(paths.Select(path => path.ToString()));
            }

            await Reading();
            return paths.ToDictionary(path => path, _ => (object?)7d);
        }
    }
}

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
using ReeveWorkflow.Core.Expressions;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluatorRowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-18T10:00:00Z");

    private readonly string _databaseName = Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_definition_is_evaluated_and_its_value_answered()
    {
        var services = Services();
        var evaluator = Evaluator(services.GetRequiredService<IServiceScopeFactory>(), HelperTestGraphs.Empty(), new RecordingResolver());

        var evaluation = await evaluator.EvaluateAsync(Definition("${helper.current}"), CancellationToken.None);

        evaluation.ValueJson.Should().Be("7");
    }

    [Fact]
    public async Task Evaluation_reads_the_keys_of_the_definition_it_is_given()
    {
        var resolver = new RecordingResolver();
        var services = Services();
        var id = Guid.NewGuid();
        var (graphs, _) = HelperTestGraphs.WithHelpers(
            (id, "derived", ["helper:older"]));
        var evaluator = Evaluator(services.GetRequiredService<IServiceScopeFactory>(), graphs, resolver);

        await evaluator.EvaluateAsync(Definition("${helper.current}", id), CancellationToken.None);

        resolver.ReadKeys.Should().Contain("current").And.NotContain("older");
    }

    [Fact]
    public async Task No_more_helpers_than_configured_are_evaluated_at_once()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var resolver = new RecordingResolver
        {
            Reading = () =>
            {
                Interlocked.Increment(ref running);
                return gate.Task;
            },
        };
        var services = Services();
        var evaluator = Evaluator(
            services.GetRequiredService<IServiceScopeFactory>(), HelperTestGraphs.Empty(), resolver,
            new HelpersOptions { WorkerMaxParallel = 2 });

        var evaluations = Enumerable.Range(0, 4)
            .Select(_ => evaluator.EvaluateAsync(Definition("${helper.current}"), CancellationToken.None)).ToArray();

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

        var id = Guid.NewGuid();
        var helper = Definition("""jsonPath(${deviceRaw.kitchen}, "$.v", "Number")""", id);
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
            new FakeHelperEvaluationResolvers(new RecordingResolver()),
            Options.Create(new HelpersOptions()),
            graphs,
            new HelperTypedTreeCache(),
            new HelperEvaluationContextBuilder(
                clock, HomeConfigs.Default, view, HelperContexts.IngestViews(scopes, clock), new FakeLiveDeviceStates(scopes),
                Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions())),
            NullLogger<HelperEvaluator>.Instance);

        var lagging = await evaluator.EvaluateAsync(helper, CancellationToken.None);

        lagging.Status.Should().Be(HelperEvaluationStatus.Ok, lagging.Detail);
        lagging.ValueJson.Should().Be("1");
        requests.Requested.Should().BeEmpty();

        view.Publish(DeviceState.Load([new DeviceRow(deviceId, "pantry", "Sensor", null, [])]));

        requests.Requested.Should().Equal(id);
        (await evaluator.EvaluateAsync(helper, CancellationToken.None)).Status.Should().Be(HelperEvaluationStatus.UnresolvedReference);
    }

    private ServiceProvider Services() => new ServiceCollection()
        .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
        .BuildServiceProvider();

    private static HelperDefinition Definition(string body, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), "derived", null, HelperType.ExpressionDerived, "Number", body, 0);

    private ReeveDbContext Open() => new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);

    private static HelperEvaluator Evaluator(
        IServiceScopeFactory scopes, HelperGraphs graphs, IHelperResolver resolver, HelpersOptions? options = null) => new(
        new FakeHelperEvaluationResolvers(resolver),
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

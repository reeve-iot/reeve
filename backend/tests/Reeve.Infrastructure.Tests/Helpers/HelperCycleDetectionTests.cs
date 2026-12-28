#pragma warning disable CA1861 // Avoid constant arrays as arguments
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Persistence;
using Xunit;
using NSubstitute;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperCycleDetectionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly Guid UserId = Guid.NewGuid();

    private static ReeveDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ReeveDbContext(options);
    }

    private static Helper NewHelper(Guid id, string name, Guid? deviceId = null) =>
        new(id, HelperType.ExpressionDerived, name, name, "null", "{}", deviceId, UserId, Now);

    private static Helper ExpressionHelper(Guid id, string name, string expression)
    {
        var helper = NewHelper(id, name);
        helper.SetExpression(expression, 0, Now);
        return helper;
    }

    private static void AddDependency(ReeveDbContext db, Guid helperId, string key) =>
        db.HelperExpressionDependencies.Add(new HelperExpressionDependency(Guid.NewGuid(), helperId, key, Now));

    [Fact]
    public async Task Check_rejects_a_cycle_from_stored_edges_and_proposed_edges()
    {
        await using var db = CreateDb();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(a, "a"), NewHelper(b, "b"));
        AddDependency(db, a, "helper:b");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.Check(b, new HashSet<string>(StringComparer.Ordinal) { "helper:a" });

        act.Should().Throw<HelperCycleDetectedException>();
    }

    [Fact]
    public async Task Check_rejects_cycle_through_standalone_helper()
    {
        await using var db = CreateDb();
        var plugin = new DeviceSource(Guid.NewGuid(), "sensor", "Sensor", null, Now);
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "kitchen", null, plugin, Now));
        var standalone = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var x = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(standalone, "mode"), NewHelper(attached, "mode", deviceId), NewHelper(x, "x"));
        AddDependency(db, x, "helper:mode");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.Check(standalone, new HashSet<string>(StringComparer.Ordinal) { "helper:x" });

        act.Should().Throw<HelperCycleDetectedException>("the standalone mode -> x -> standalone mode path closes");
    }

    [Fact]
    public async Task Check_does_not_merge_stored_edges_of_same_named_scoped_helpers()
    {
        await using var db = CreateDb();
        var plugin = new DeviceSource(Guid.NewGuid(), "sensor", "Sensor", null, Now);
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "kitchen", null, plugin, Now));
        var standalone = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var x = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(standalone, "mode"), NewHelper(attached, "mode", deviceId), NewHelper(x, "x"));
        AddDependency(db, attached, "helper:x");
        AddDependency(db, x, "helper:mode");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.Check(standalone,
            new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });

        act.Should().NotThrow("the stored path ends at the standalone node, while the attached node stays distinct");
    }

    [Fact]
    public async Task Check_replaces_stored_edges_and_resolves_a_previously_dangling_edge()
    {
        await using var db = CreateDb();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        db.Helpers.Add(NewHelper(a, "a"));
        AddDependency(db, a, "helper:b");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.Check(b, new HashSet<string>(StringComparer.Ordinal) { "helper:a" }, "helper:b");

        act.Should().Throw<HelperCycleDetectedException>();
    }

    [Fact]
    public async Task Check_does_not_keep_a_helpers_old_edges_when_replacing_them()
    {
        await using var db = CreateDb();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(a, "a"), NewHelper(b, "b"));
        AddDependency(db, a, "helper:b");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        graph.Check(a, new HashSet<string>(StringComparer.Ordinal) { "helper:c" });
        var act = () => graph.Check(b, new HashSet<string>(StringComparer.Ordinal) { "helper:a" });

        act.Should().NotThrow("the updated a -> c edge replaces a -> b, so b -> a does not close a cycle");
    }

    [Fact]
    public async Task Check_rejects_a_self_cycle()
    {
        await using var db = CreateDb();
        var a = Guid.NewGuid();
        db.Helpers.Add(NewHelper(a, "a"));
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.Check(a, new HashSet<string>(StringComparer.Ordinal) { "helper:a" });

        act.Should().Throw<HelperCycleDetectedException>();
    }

    [Fact]
    public async Task Check_accepts_a_diamond_dependency_graph()
    {
        await using var db = CreateDb();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(a, "a"), NewHelper(b, "b"), NewHelper(c, "c"), NewHelper(d, "d"));
        AddDependency(db, a, "helper:b");
        AddDependency(db, a, "helper:c");
        AddDependency(db, b, "helper:d");
        AddDependency(db, c, "helper:d");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.Check(a, new HashSet<string>(StringComparer.Ordinal)
        {
            "helper:b", "helper:c"
        });

        act.Should().NotThrow("both branches converge on d without returning to a");
    }

    [Fact]
    public async Task Check_for_a_helper_deleted_after_the_graph_read_returns_not_found()
    {
        await using var db = CreateDb();
        var helperId = Guid.NewGuid();
        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);

        var act = () => graph.Check(helperId, new HashSet<string>(StringComparer.Ordinal) { "device:kitchen:temperature" });

        act.Should().Throw<HelperNotFoundDomainException>();
    }

    [Fact]
    public void FindCycles_returns_each_cycle_and_ignores_dependents_outside_the_cycle()
    {
        var graph = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal)
        {
            ["helper:a"] = ["helper:b"],
            ["helper:b"] = ["helper:c"],
            ["helper:c"] = ["helper:a"],
            ["helper:outside"] = ["helper:a"],
            ["helper:self"] = ["helper:self"],
        };

        var cycles = HelperCycleDetector.FindCycles(graph);

        cycles.Should().HaveCount(2);
        cycles.SelectMany(cycle => cycle).Should().Contain(new[] { "helper:a", "helper:b", "helper:c", "helper:self" });
        cycles.Should().NotContain(cycle => cycle.Contains("helper:outside", StringComparer.Ordinal));
    }

    [Fact]
    public async Task Device_rename_cycle_check_uses_the_stored_edge_resolver()
    {
        await using var db = CreateDb();
        var plugin = new DeviceSource(Guid.NewGuid(), "sensor", "Sensor", null, Now);
        var deviceId = Guid.NewGuid();
        var targetDeviceId = Guid.NewGuid();
        db.LogicalDevices.AddRange(
            new LogicalDevice(deviceId, "Sensor", "old", null, plugin, Now),
            new LogicalDevice(targetDeviceId, "Sensor", "new", null, plugin, Now));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(a, "a", deviceId), NewHelper(b, "b", targetDeviceId));
        AddDependency(db, a, "helper:new:b");
        AddDependency(db, b, "helper:new:a");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.CheckDeviceRename(deviceId, "new");

        act.Should().Throw<HelperCycleDetectedException>();
    }

    [Fact]
    public async Task Unrelated_stored_cycle_does_not_refuse_rename_without_attached_helpers()
    {
        await using var db = CreateDb();
        var plugin = new DeviceSource(Guid.NewGuid(), "sensor", "Sensor", null, Now);
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "lamp", null, plugin, Now));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(a, "a"), NewHelper(b, "b"));
        AddDependency(db, a, "helper:b");
        AddDependency(db, b, "helper:a");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.CheckDeviceRename(deviceId, "desk lamp");

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Unrelated_stored_cycle_does_not_refuse_rekey_of_attached_helper_nodes()
    {
        await using var db = CreateDb();
        var plugin = new DeviceSource(Guid.NewGuid(), "sensor", "Sensor", null, Now);
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "old", null, plugin, Now));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var attached = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(a, "a"), NewHelper(b, "b"), NewHelper(attached, "c", deviceId));
        AddDependency(db, a, "helper:b");
        AddDependency(db, b, "helper:a");
        AddDependency(db, attached, "helper:leaf");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.CheckDeviceRename(deviceId, "new");

        act.Should().NotThrow("the renamed helper remains acyclic and separate from the stored A/B cycle");
    }

    [Fact]
    public async Task Rename_is_refused_when_rekeyed_helper_joins_an_existing_cycle_component()
    {
        await using var db = CreateDb();
        var plugin = new DeviceSource(Guid.NewGuid(), "sensor", "Sensor", null, Now);
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "old", null, plugin, Now));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var attached = Guid.NewGuid();
        db.Helpers.AddRange(NewHelper(a, "a"), NewHelper(b, "b"), NewHelper(attached, "c", deviceId));
        AddDependency(db, a, "helper:b");
        AddDependency(db, a, "helper:new:c");
        AddDependency(db, b, "helper:a");
        AddDependency(db, attached, "helper:a");
        await db.SaveChangesAsync();

        var graph = await HelperDependencyGraph.ReadAsync(db, CancellationToken.None);
        var act = () => graph.CheckDeviceRename(deviceId, "new");

        act.Should().Throw<HelperCycleDetectedException>()
            .Where(exception => exception.CyclePath.Contains("helper:new:c", StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_member_of_a_stored_cycle_is_not_evaluated()
    {
        var databaseName = Guid.NewGuid().ToString("N");
        var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var outside = Guid.NewGuid();
        await using (var db = new ReeveDbContext(dbOptions))
        {
            db.Helpers.AddRange(ExpressionHelper(a, "a", "${helper.b}"),
                ExpressionHelper(b, "b", "${helper.a}"), ExpressionHelper(outside, "outside", "${helper.a}"));
            AddDependency(db, a, "helper:b");
            AddDependency(db, b, "helper:a");
            AddDependency(db, outside, "helper:a");
            await db.SaveChangesAsync();
        }

        await using var provider = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName))
            .BuildServiceProvider();
        var graph = HelperTestGraphs.WithHelpers(
            (a, "a", ["helper:b"]), (b, "b", ["helper:a"]), (outside, "outside", ["helper:a"]));
        var evaluator = new HelperEvaluator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new TestClock(Now),
            Options.Create(new HelpersOptions()),
            graph.Graphs,
            new HelperTypedTreeCache(), HelperContexts.Builder(provider.GetRequiredService<IServiceScopeFactory>(), new TestClock(Now), HomeConfigs.Default), NullLogger<HelperEvaluator>.Instance);

        await evaluator.EvaluateAsync(a, CancellationToken.None);
        await evaluator.EvaluateAsync(outside, CancellationToken.None);

        await using (var db = new ReeveDbContext(dbOptions))
        {
            (await StatusOfAsync(db, a)).Should().Be(HelperEvaluationStatus.Unknown);
            (await StatusOfAsync(db, outside)).Should().NotBe(HelperEvaluationStatus.Unknown);
            var edge = await db.HelperExpressionDependencies.SingleAsync(row => row.HelperId == a);
            db.HelperExpressionDependencies.Remove(edge);
            await db.SaveChangesAsync();
        }
        graph.Helpers.Publish(HelperTestGraphs.StateOf(
            (a, "a", []), (b, "b", ["helper:a"]), (outside, "outside", ["helper:a"])));
        await evaluator.EvaluateAsync(a, CancellationToken.None);
        await using (var db = new ReeveDbContext(dbOptions))
        {
            (await StatusOfAsync(db, a)).Should().NotBe(HelperEvaluationStatus.Unknown);
        }
    }

    [Fact]
    public void A_long_acyclic_helper_chain_has_no_cycle_members_even_after_many_changes()
    {
        var graph = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
        for (var i = 0; i < 60; i++)
            graph[$"helper:{i}"] = i == 59 ? Array.Empty<string>() : [$"helper:{i + 1}"];
        var components = HelperCycleDetector.FindCycles(graph);

        components.Should().BeEmpty();
    }

    [Fact]
    public async Task A_busy_acyclic_chain_is_evaluated_every_time()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options;
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        await using (var db = new ReeveDbContext(dbOptions))
        {
            db.Helpers.AddRange(ids.Select((id, index) => ExpressionHelper(id, $"h{index}",
                index == ids.Length - 1 ? "1" : $"${{helper.h{index + 1}}}")));
            for (var index = 0; index < ids.Length - 1; index++)
                AddDependency(db, ids[index], $"helper:h{index + 1}");
            await db.SaveChangesAsync();
        }

        await using var services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(dbName))
            .BuildServiceProvider();
        var graph = HelperTestGraphs.WithHelpers(
            ids.Select((id, index) => (id, $"h{index}", index == ids.Length - 1
                ? Array.Empty<string>() : new[] { $"helper:h{index + 1}" })).ToArray());
        var evaluator = new HelperEvaluator(
            services.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new TestClock(Now), Options.Create(new HelpersOptions()), graph.Graphs,
            new HelperTypedTreeCache(), HelperContexts.Builder(services.GetRequiredService<IServiceScopeFactory>(), new TestClock(Now), HomeConfigs.Default), NullLogger<HelperEvaluator>.Instance);

        for (var tick = 0; tick < 25; tick++)
            await evaluator.EvaluateAsync(ids[0], CancellationToken.None);

        await using (var db = new ReeveDbContext(dbOptions))
        {
            (await StatusOfAsync(db, ids[0])).Should().NotBe(HelperEvaluationStatus.Unknown);
        }

        var current = graph.Graphs.TryGet();
        current.Should().NotBeNull();
        ids.Should().NotBeEmpty().And.OnlyContain(id => !current!.IsCycleMember(id));
    }

    private static async Task<HelperEvaluationStatus> StatusOfAsync(ReeveDbContext db, Guid helperId) =>
        (await db.Helpers.AsNoTracking().SingleAsync(helper => helper.Id == helperId)).LastEvaluationStatus;
}

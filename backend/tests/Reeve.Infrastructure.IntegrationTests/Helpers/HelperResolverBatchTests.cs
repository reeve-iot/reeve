using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Expressions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperResolverBatchTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
    private readonly HelperQueryCounter _queries = new();
    private ServiceProvider _services = null!;
    private HelperResolver _resolver = null!;
    private ServiceProvider _uncounted = null!;
    private string _databaseName = null!;

    public async ValueTask InitializeAsync()
    {
        _databaseName = "helper-resolver-batch-" + Guid.NewGuid().ToString("n")[..12];
        var userId = Guid.NewGuid();
        await using (var seed = await TestDbContextFactory.CreateAsync(_databaseName))
            await seed.SeedUserAsync(userId);

        _userId = userId;
        _services = new ServiceCollection()
            .AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(
                _databaseName, ensureFresh: false, ensureCreated: false, interceptors: [_queries]))
            .BuildServiceProvider();
        _uncounted = new ServiceCollection()
            .AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(_databaseName, ensureFresh: false, ensureCreated: false))
            .BuildServiceProvider();
        _resolver = HelperContexts.Resolver(_services.GetRequiredService<IServiceScopeFactory>(), Values());
    }

    private FakeLiveHelperValues Values() => new(_uncounted.GetRequiredService<IServiceScopeFactory>());

    private Guid _userId;

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _uncounted.DisposeAsync();
    }

    private static HelperPath Path(params string[] segments) => new(segments);

    private async Task SeedAsync(Action<ReeveDbContext> seed)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> DeviceAsync(string friendlyName, bool retired = false)
    {
        var id = Guid.NewGuid();
        await SeedAsync(db =>
        {
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(
                db, id, "ext-" + id.ToString("n"), friendlyName, "Switch", null, DeviceAvailability.Online, Now);
            if (retired)
                db.Entry(device).Property(d => d.RetiredAtUtc).CurrentValue = Now;
        });
        return id;
    }

    private Task HelperAsync(HelperType type, string name, string valueJson, Guid? deviceId = null) =>
        SeedAsync(db => db.Helpers.Add(new Helper(Guid.NewGuid(), type, name, name, valueJson, "{}", deviceId, _userId, Now)));

    private async Task SeedMixedAsync()
    {
        await HelperAsync(HelperType.Boolean, "flag", "true");
        await HelperAsync(HelperType.Number, "level", "21.5");
        await HelperAsync(HelperType.Counter, "count", "7");
        await HelperAsync(HelperType.Counter, "presses", "3", await DeviceAsync("Lamp"));
        await HelperAsync(HelperType.Counter, "presses", "4", await DeviceAsync("Hall"));
    }

    [Fact]
    public async Task A_mixed_batch_is_checked_with_one_non_blocking_query()
    {
        await SeedMixedAsync();
        HelperPath[] paths = [Path("flag"), Path("level"), Path("count"), Path("Lamp", "presses"), Path("Hall", "presses"), Path("missing")];
        var before = _queries.Total;

        var answers = await _resolver.CheckAsync(paths, CancellationToken.None);

        (_queries.Total - before).Should().Be(1);
        _queries.Synchronous.Should().Be(0);
        answers[Path("flag")].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Boolean"));
        answers[Path("level")].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number"));
        answers[Path("count")].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int"));
        answers[Path("Lamp", "presses")].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int"));
        answers[Path("Hall", "presses")].Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int"));
        answers[Path("missing")].Should().Be(NamespacePathCheckAnswer.No);
    }

    [Fact]
    public async Task A_mixed_batch_is_read_with_one_non_blocking_query()
    {
        await SeedMixedAsync();
        HelperPath[] paths = [Path("flag"), Path("level"), Path("count"), Path("Lamp", "presses"), Path("Hall", "presses"), Path("missing")];
        var before = _queries.Total;

        var values = await _resolver.ReadAsync(paths, CancellationToken.None);

        (_queries.Total - before).Should().Be(1);
        _queries.Synchronous.Should().Be(0);
        values.Should().HaveCount(5);
        values[Path("flag")].Should().Be(true);
        values[Path("level")].Should().Be(21.5);
        values[Path("count")].Should().Be(7L);
        values[Path("Lamp", "presses")].Should().Be(3L);
        values[Path("Hall", "presses")].Should().Be(4L);
        values.Should().NotContainKey(Path("missing"));
    }

    [Fact]
    public async Task A_batch_asks_one_query_however_many_paths_it_holds()
    {
        for (var i = 0; i < 12; i++)
            await HelperAsync(HelperType.Counter, "h" + i, i.ToString());
        var paths = Enumerable.Range(0, 12).Select(i => Path("h" + i)).ToList();
        var before = _queries.Total;

        var values = await _resolver.ReadAsync(paths, CancellationToken.None);

        values.Should().HaveCount(12);
        (_queries.Total - before).Should().Be(1);
    }

    [Fact]
    public async Task Names_the_views_know_are_read_without_a_statement()
    {
        var lamp = await DeviceAsync("Lamp");
        await HelperAsync(HelperType.Boolean, "flag", "true");
        await HelperAsync(HelperType.Counter, "presses", "3", lamp);
        await using var scope = _uncounted.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Helpers.AsNoTracking()
            .Select(helper => new HelperRow(helper.Id, helper.Name, helper.AttachedToLogicalDeviceId, null, 0))
            .ToListAsync();
        var resolver = HelperContexts.Resolver(
            _services.GetRequiredService<IServiceScopeFactory>(), Values(),
            new FakeConfigView<HelperState>(HelperState.Load(rows, [])),
            new FakeConfigView<DeviceState>(DeviceState.Load([new DeviceRow(lamp, "Lamp", "Switch", null, [])])));
        var before = _queries.Total;

        var values = await resolver.ReadAsync([Path("flag"), Path("Lamp", "presses")], CancellationToken.None);

        (_queries.Total - before).Should().Be(0);
        values[Path("flag")].Should().Be(true);
        values[Path("Lamp", "presses")].Should().Be(3L);
    }

    [Fact]
    public async Task A_batch_of_paths_that_can_name_nothing_asks_nothing()
    {
        var before = _queries.Total;

        var answers = await _resolver.CheckAsync([Path("Lamp", "x", "presses"), Path()], CancellationToken.None);
        var values = await _resolver.ReadAsync([Path("Lamp", "x", "presses")], CancellationToken.None);

        (_queries.Total - before).Should().Be(0);
        answers.Values.Should().NotBeEmpty().And.OnlyContain(answer => answer.Equals(NamespacePathCheckAnswer.No));
        values.Should().BeEmpty();
    }

    [Fact]
    public async Task A_path_is_matched_to_its_own_device_and_helper_not_to_another_pair_of_the_batch()
    {
        await HelperAsync(HelperType.Counter, "presses", "3", await DeviceAsync("Lamp"));
        await HelperAsync(HelperType.Counter, "hits", "5", await DeviceAsync("Hall"));
        HelperPath[] paths = [Path("Lamp", "presses"), Path("Hall", "hits"), Path("Lamp", "hits"), Path("Hall", "presses")];

        var answers = await _resolver.CheckAsync(paths, CancellationToken.None);
        var values = await _resolver.ReadAsync(paths, CancellationToken.None);

        answers[Path("Lamp", "presses")].Verdict.Should().Be(NamespacePathCheck.Yes);
        answers[Path("Hall", "hits")].Verdict.Should().Be(NamespacePathCheck.Yes);
        answers[Path("Lamp", "hits")].Should().Be(NamespacePathCheckAnswer.No);
        answers[Path("Hall", "presses")].Should().Be(NamespacePathCheckAnswer.No);
        values.Should().HaveCount(2).And.ContainKey(Path("Lamp", "presses")).And.ContainKey(Path("Hall", "hits"));
    }

    [Fact]
    public async Task A_standalone_path_never_matches_an_attached_helper_of_that_name()
    {
        await HelperAsync(HelperType.Counter, "presses", "3", await DeviceAsync("Lamp"));
        await HelperAsync(HelperType.Counter, "other", "1");

        var answers = await _resolver.CheckAsync([Path("presses"), Path("other")], CancellationToken.None);

        answers[Path("presses")].Should().Be(NamespacePathCheckAnswer.No);
        answers[Path("other")].Verdict.Should().Be(NamespacePathCheck.Yes);
    }

    [Fact]
    public async Task A_retired_device_is_not_matched_and_two_live_devices_of_one_name_are_ambiguous_inside_a_batch()
    {
        await HelperAsync(HelperType.Counter, "presses", "1", await DeviceAsync("Old", retired: true));
        await HelperAsync(HelperType.Counter, "presses", "2", await DeviceAsync("Old"));
        await HelperAsync(HelperType.Counter, "presses", "3", await DeviceAsync("Twin"));
        await HelperAsync(HelperType.Counter, "presses", "4", await DeviceAsync("Twin"));
        await HelperAsync(HelperType.Counter, "presses", "5", await DeviceAsync("Gone", retired: true));
        await HelperAsync(HelperType.Boolean, "flag", "false");

        var values = await _resolver.ReadAsync(
            [Path("Old", "presses"), Path("Twin", "presses"), Path("Gone", "presses"), Path("presses"), Path("flag")], CancellationToken.None);

        values.Should().HaveCount(2);
        values[Path("Old", "presses")].Should().Be(2L, "the retired device of that name is not a match, so its live replacement answers");
        values.Should().NotContainKey(Path("presses"), "no unattached helper has that name, whichever devices carry one");
        values[Path("flag")].Should().Be(false);
    }
}

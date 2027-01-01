using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Expressions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperResolverTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private readonly ServiceProvider _services;
    private readonly HelperResolver _resolver;

    public HelperResolverTests()
    {
        var database = Guid.NewGuid().ToString("N");
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        _resolver = HelperContexts.Resolver(_services.GetRequiredService<IServiceScopeFactory>());
    }

    public void Dispose() => _services.Dispose();

    private NamespacePathCheckAnswer Check(string[] segments)
    {
        var path = new HelperPath(segments);
        return _resolver.CheckAsync([path], CancellationToken.None).AsTask().GetAwaiter().GetResult()[path];
    }

    private (bool Found, object? Value) Resolve(string[] segments)
    {
        var path = new HelperPath(segments);
        var values = _resolver.ReadAsync([path], CancellationToken.None).AsTask().GetAwaiter().GetResult();
        return values.TryGetValue(path, out var value) ? (true, value) : (false, null);
    }

    private void Seed(Action<ReeveDbContext> seed)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        seed(db);
        db.SaveChanges();
    }

    private void Helper(HelperType type, string name, string valueJson, Guid? deviceId = null) =>
        Seed(db => db.Helpers.Add(new Helper(Guid.NewGuid(), type, name, name, valueJson, "{}", deviceId, Guid.NewGuid(), Now)));

    private Guid Device(string friendlyName, bool retired = false)
    {
        var id = Guid.NewGuid();
        Seed(db =>
        {
            var device = new LogicalDevice(id, "Switch", friendlyName, null,
                new DeviceSource(Guid.NewGuid(), $"src-{id:N}", "Switch", null, Now), Now);
            db.LogicalDevices.Add(device);
            if (retired)
                db.Entry(device).Property(d => d.RetiredAtUtc).CurrentValue = Now;
        });
        return id;
    }

    [Fact]
    public async Task A_name_the_view_knows_is_resolved_without_reading_the_rows()
    {
        Helper(HelperType.Number, "stored_name", "4");
        var id = StoredId("stored_name");
        var resolver = Over(new FakeConfigView<HelperState>(HelperState.Load([new HelperRow(id, "view_name", null)], [])));
        var path = new HelperPath(["view_name"]);

        var values = await resolver.ReadAsync([path], CancellationToken.None);

        values[path].Should().Be(4d);
    }

    [Fact]
    public async Task Paths_resolve_to_the_ids_of_the_helpers_their_values_are_read_from()
    {
        var device = Device("Porch");
        Helper(HelperType.Number, "stored", "4");
        Helper(HelperType.Number, "armed", "5", device);
        Helper(HelperType.Number, "recreated", "6");
        var resolver = Over(new FakeConfigView<HelperState>(HelperState.Load([new HelperRow(Guid.NewGuid(), "recreated", null)], [])));
        var stored = new HelperPath(["stored"]);
        var armed = new HelperPath(["Porch", "armed"]);
        var recreated = new HelperPath(["recreated"]);

        var ids = await resolver.ResolveIdsAsync([stored, armed, recreated, new HelperPath(["nothing"])], CancellationToken.None);

        ids.Should().Equal(new Dictionary<HelperPath, Guid>
        {
            [stored] = StoredId("stored"),
            [armed] = StoredId("armed"),
            [recreated] = StoredId("recreated"),
        });
    }

    [Fact]
    public async Task A_helper_created_again_under_a_name_the_view_still_holds_is_found_in_its_row()
    {
        Helper(HelperType.Number, "h", "4");
        var resolver = Over(new FakeConfigView<HelperState>(HelperState.Load([new HelperRow(Guid.NewGuid(), "h", null)], [])));
        var path = new HelperPath(["h"]);

        var values = await resolver.ReadAsync([path], CancellationToken.None);

        values[path].Should().Be(4d);
    }

    [Fact]
    public async Task A_helper_is_read_by_its_id_from_the_view_and_from_its_row()
    {
        var device = Device("Porch");
        Helper(HelperType.Number, "stored", "4");
        Helper(HelperType.Number, "armed", "5", device);
        var stored = StoredId("stored");
        var armed = StoredId("armed");
        var fromView = Over(new FakeConfigView<HelperState>(HelperState.Load([new HelperRow(stored, "stored", null)], [])));
        var fromRows = Over(new FakeConfigView<HelperState>());
        var paths = new[] { new HelperPath([stored.ToString("N")]), new HelperPath([armed.ToString("N").ToUpperInvariant()]) };

        foreach (var resolver in new[] { fromView, fromRows })
        {
            var values = await resolver.ReadAsync(paths, CancellationToken.None);

            values[paths[0]].Should().Be(4d);
            values[paths[1]].Should().Be(5d);
        }
    }

    [Fact]
    public async Task A_helper_of_a_retired_device_is_not_read_by_its_id()
    {
        var device = Device("Porch", retired: true);
        Helper(HelperType.Number, "armed", "5", device);
        var path = new HelperPath([StoredId("armed").ToString("N")]);

        var values = await Over(new FakeConfigView<HelperState>()).ReadAsync([path], CancellationToken.None);

        values.Should().BeEmpty();
    }

    [Fact]
    public async Task A_helper_named_like_an_id_is_read_before_the_helper_of_that_id()
    {
        Helper(HelperType.Number, "other", "4");
        var other = StoredId("other");
        Helper(HelperType.Number, other.ToString("N"), "9");
        var path = new HelperPath([other.ToString("N")]);

        var values = await Over(new FakeConfigView<HelperState>()).ReadAsync([path], CancellationToken.None);

        values[path].Should().Be(9d);
    }

    private HelperResolver Over(FakeConfigView<HelperState> view) => HelperContexts.Resolver(
        _services.GetRequiredService<IServiceScopeFactory>(), helpers: view,
        devices: new FakeConfigView<DeviceState>(DeviceState.Load([])));

    private Guid StoredId(string name)
    {
        using var scope = _services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Helpers.Single(helper => helper.Name == name).Id;
    }

    [Theory]
    [InlineData(HelperType.Boolean, "true", "Boolean")]
    [InlineData(HelperType.Number, "21.5", "Number")]
    [InlineData(HelperType.Counter, "7", "Int")]
    [InlineData(HelperType.DateTime, "1000000000", "Int")]
    public void A_value_helper_is_answered_with_its_term(HelperType type, string stored, string term)
    {
        Helper(type, "h", stored);

        Check(["h"]).Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, term));
    }

    [Fact]
    public void Each_value_helper_reads_in_its_terms_CLR_type()
    {
        Helper(HelperType.Boolean, "flag", "true");
        Helper(HelperType.Number, "level", "21.5");
        Helper(HelperType.Counter, "count", "7");
        Helper(HelperType.DateTime, "since", "1000000000");

        Resolve(["flag"]).Should().Be((true, (object?)true));
        Resolve(["level"]).Value.Should().BeOfType<double>().Which.Should().Be(21.5);
        Resolve(["count"]).Value.Should().BeOfType<long>().Which.Should().Be(7L);
        Resolve(["since"]).Value.Should().BeOfType<long>().Which.Should().Be(1000000000L);
    }

    [Fact]
    public void An_expression_derived_helper_without_a_declared_term_is_not_answered()
    {
        Helper(HelperType.ExpressionDerived, "derived", "null");

        Check(["derived"]).Should().Be(NamespacePathCheckAnswer.No);
        Resolve(["derived"]).Should().Be((false, (object?)null));
    }

    private void Derived(string name, string resultType, string valueJson, Guid? deviceId = null) =>
        Seed(db => db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, name, name, valueJson, "{}", deviceId,
            Guid.NewGuid(), Now, resultType: resultType)));

    [Theory]
    [InlineData("Boolean")]
    [InlineData("Int")]
    [InlineData("Number?")]
    [InlineData("String")]
    [InlineData("DateTime?")]
    [InlineData("Collection<String>")]
    public void An_expression_derived_helper_is_answered_with_its_declared_result_type(string declared)
    {
        Derived("derived", declared, "null");

        Check(["derived"]).Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, declared));
    }

    [Fact]
    public void An_expression_derived_helper_whose_stored_result_type_is_not_a_term_is_not_answered()
    {
        Derived("derived", "Json", "null");

        Check(["derived"]).Should().Be(NamespacePathCheckAnswer.No);
        Resolve(["derived"]).Should().Be((false, (object?)null));
    }

    [Fact]
    public void An_expression_derived_helper_reads_its_last_evaluation_in_the_CLR_type_of_its_term()
    {
        Derived("count", "Int", "7");
        Derived("level", "Number", "21.5");
        Derived("flag", "Boolean", "false");
        Derived("label", "String", "\"warm\"");
        Derived("tags", "Collection<String>", "[\"a\",\"b\"]");

        Resolve(["count"]).Value.Should().BeOfType<long>().Which.Should().Be(7L);
        Resolve(["level"]).Value.Should().BeOfType<double>().Which.Should().Be(21.5);
        Resolve(["flag"]).Value.Should().Be(false);
        Resolve(["label"]).Value.Should().Be("warm");
        Resolve(["tags"]).Value.Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().Equal("a", "b");
    }

    [Fact]
    public void Before_its_first_evaluation_a_derived_helper_reads_null_under_a_nullable_term_and_fails_under_another()
    {
        Derived("maybe", "Number?", "null");
        Derived("sure", "Number", "null");

        Resolve(["maybe"]).Should().Be((true, (object?)null));
        Resolve(["sure"]).Should().Be((false, (object?)null));
    }

    [Fact]
    public void A_derived_helper_value_off_its_declared_term_fails_the_read()
    {
        Derived("count", "Int", "\"seven\"");
        Derived("level", "Number", "5.5.5");

        Resolve(["count"]).Should().Be((false, (object?)null));
        Resolve(["level"]).Should().Be((false, (object?)null));
    }

    [Fact]
    public void An_attached_derived_helper_is_answered_by_the_same_path_rule()
    {
        var lamp = Device("Lamp");
        Derived("score", "Int", "3", lamp);

        Check(["Lamp", "score"]).Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int"));
        Resolve(["Lamp", "score"]).Should().Be((true, (object?)3L));
    }

    [Fact]
    public void A_stored_value_that_does_not_read_as_its_term_fails_the_read()
    {
        Helper(HelperType.Number, "level", "\"warm\"");

        Resolve(["level"]).Should().Be((false, (object?)null));
    }

    [Fact]
    public void One_segment_names_a_helper_attached_to_no_device()
    {
        var lamp = Device("Lamp");
        Helper(HelperType.Boolean, "on", "true", lamp);

        Check(["on"]).Should().Be(NamespacePathCheckAnswer.No);
        Resolve(["on"]).Found.Should().BeFalse();
    }

    [Fact]
    public void Two_segments_name_the_helper_of_the_live_device_with_that_friendly_name()
    {
        var lamp = Device("Lamp");
        Helper(HelperType.Counter, "presses", "3", lamp);

        Check(["Lamp", "presses"]).Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int"));
        Resolve(["Lamp", "presses"]).Should().Be((true, (object?)3L));
    }

    [Fact]
    public void A_retired_device_is_not_matched_so_its_replacement_answers()
    {
        Helper(HelperType.Counter, "presses", "1", Device("Lamp", retired: true));
        Helper(HelperType.Counter, "presses", "2", Device("Lamp"));

        Check(["Lamp", "presses"]).Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Int"));
        Resolve(["Lamp", "presses"]).Should().Be((true, (object?)2L));
    }

    [Fact]
    public void A_helper_of_a_retired_device_alone_is_not_found()
    {
        Helper(HelperType.Counter, "presses", "1", Device("Lamp", retired: true));

        Check(["Lamp", "presses"]).Should().Be(NamespacePathCheckAnswer.No);
        Resolve(["Lamp", "presses"]).Should().Be((false, (object?)null));
    }

    [Fact]
    public void A_path_naming_a_helper_on_two_live_devices_of_one_name_is_not_found()
    {
        Helper(HelperType.Counter, "presses", "1", Device("Lamp"));
        Helper(HelperType.Counter, "presses", "2", Device("Lamp"));

        Check(["Lamp", "presses"]).Should().Be(NamespacePathCheckAnswer.No);
        Resolve(["Lamp", "presses"]).Should().Be((false, (object?)null));
    }

    [Fact]
    public void A_path_of_three_or_more_segments_names_nothing()
    {
        Helper(HelperType.Counter, "presses", "3", Device("Lamp"));

        Check(["Lamp", "x", "presses"]).Should().Be(NamespacePathCheckAnswer.No);
        Resolve(["Lamp", "x", "presses"]).Should().Be((false, (object?)null));
    }
}

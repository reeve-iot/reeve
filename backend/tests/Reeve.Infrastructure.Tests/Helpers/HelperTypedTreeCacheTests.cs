using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Expressions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperTypedTreeCacheTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private readonly string _databaseName = Guid.NewGuid().ToString("N");
    private readonly HelperTypedTreeCache _cache = new();
    private ServiceProvider _services = null!;
    private HelperEvaluator _evaluator = null!;

    public ValueTask InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
            .BuildServiceProvider();
        _evaluator = new HelperEvaluator(
            new FakeHelperEvaluationResolvers(new SourceNumber()),
            Options.Create(new HelpersOptions()),
            HelperTestGraphs.Empty(),
            _cache,
            HelperContexts.Builder(_services.GetRequiredService<IServiceScopeFactory>(), new FixedClock(Now), HomeConfigs.Default),
            NullLogger<HelperEvaluator>.Instance);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    private ReeveDbContext Open() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);

    private static HelperDefinition Definition(Guid id, string? body, string resultType) =>
        new(id, "derived", null, HelperType.ExpressionDerived, resultType, body, 0);

    private Task<HelperEvaluation> EvaluateAsync(HelperDefinition helper) =>
        _evaluator.EvaluateAsync(helper, CancellationToken.None);

    [Fact]
    public async Task An_unchanged_helper_evaluates_over_the_tree_it_already_has()
    {
        var id = Guid.NewGuid();
        (await EvaluateAsync(Definition(id, "1 + 2", "Int"))).ValueJson.Should().Be("3");
        var first = _cache.HeldFor(id);

        (await EvaluateAsync(Definition(id, "1 + 2", "Int"))).ValueJson.Should().Be("3");

        first.Should().NotBeNull();
        _cache.HeldFor(id).Should().BeSameAs(first);
    }

    [Fact]
    public async Task An_edited_body_is_typed_again_and_evaluates_as_edited()
    {
        var id = Guid.NewGuid();
        await EvaluateAsync(Definition(id, "1 + 2", "Int"));
        var first = _cache.HeldFor(id);

        (await EvaluateAsync(Definition(id, "5 + 6", "Int"))).ValueJson.Should().Be("11");

        _cache.HeldFor(id).Should().NotBeSameAs(first).And.NotBeNull();
    }

    [Fact]
    public async Task A_helper_that_has_no_expression_body_any_more_loses_its_tree()
    {
        var id = Guid.NewGuid();
        await EvaluateAsync(Definition(id, "1 + 2", "Int"));

        await EvaluateAsync(Definition(id, null, "Int"));

        _cache.HeldFor(id).Should().BeNull();
    }

    [Fact]
    public async Task A_helper_is_typed_again_when_its_device_stops_declaring_the_key_it_reads()
    {
        var sourceId = await SeedLampAsync("light.isOn", "light.brightness");
        var id = Guid.NewGuid();
        var helper = Definition(id, $"${{device.{LampId:N}.light.brightness}}", "Number?");
        await EvaluateAsync(helper);
        var first = _cache.HeldFor(id);
        first.Should().NotBeNull();
        await using (var db = Open())
        {
            db.DeviceCurrentStates.Remove(await db.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId));
            await db.SaveChangesAsync();
            db.DeviceCurrentStates.Add(LampState(sourceId, "light.isOn"));
            await db.SaveChangesAsync();
        }

        var evaluation = await EvaluateAsync(helper);

        _cache.HeldFor(id).Should().BeNull();
        evaluation.Status.Should().Be(HelperEvaluationStatus.UnresolvedReference);
    }

    private static readonly Guid LampId = Guid.Parse("88888888-0000-0000-0000-000000000001");

    private static DeviceCurrentState LampState(Guid sourceId, params string[] declared) => new(
        sourceId,
        JsonDocument.Parse("{}"),
        Now,
        Now,
        null,
        JsonSerializer.SerializeToDocument(
            new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                [.. declared.Select(key => new CapabilityAvailability(key, key == "light.isOn" ? CapabilityKind.Toggle : CapabilityKind.Number, true, key))]),
            CapabilityDescriptorSerialization.Options));

    private async Task<Guid> SeedLampAsync(params string[] declared)
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-lamp", "Light", "1.0", Now);
        await using var db = Open();
        db.LogicalDevices.Add(new LogicalDevice(LampId, "Light", "Lamp", null, source, Now));
        await db.SaveChangesAsync();
        db.DeviceCurrentStates.Add(LampState(source.Id, declared));
        await db.SaveChangesAsync();
        return source.Id;
    }

    [Fact]
    public async Task A_helper_that_reads_another_helper_is_typed_on_every_pass()
    {
        var id = Guid.NewGuid();
        (await EvaluateAsync(Definition(id, "${helper.source} + 1", "Number"))).ValueJson.Should().Be("4");

        _cache.HeldFor(id).Should().BeNull();
    }

    [Fact]
    public async Task A_helper_that_is_refused_holds_no_tree()
    {
        var id = Guid.NewGuid();
        await EvaluateAsync(Definition(id, "1 + 2", "String"));

        _cache.HeldFor(id).Should().BeNull();
    }

    [Fact]
    public void A_tree_is_only_given_back_for_the_inputs_it_was_typed_under()
    {
        var tree = ExpressionTyper.Type("1 + 2", new ExpressionTypingScope.Builder().Build()).Tree!;
        var id = Guid.NewGuid();
        var inputs = new HelperTypingInputs("1 + 2", "Int", "Lamp\u0000light.isOn");
        _cache.Store(id, inputs, tree);

        _cache.TryGet(id, inputs with { }).Should().BeSameAs(tree);
        _cache.TryGet(id, inputs with { Body = "1 + 3" }).Should().BeNull();
        _cache.TryGet(id, inputs with { ResultType = "Number" }).Should().BeNull();
        _cache.TryGet(id, inputs with { TypingSignature = "Lamp\u0000light.isOn,light.brightness" }).Should().BeNull();
        _cache.TryGet(Guid.NewGuid(), inputs).Should().BeNull();
    }

    [Fact]
    public void The_typing_signature_moves_with_what_a_device_declares_and_not_with_what_it_holds()
    {
        static HelperDeviceReading Reading(string raw, params string[] declared) =>
            new(declared, new Dictionary<string, Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue?>(),
                JsonElement.Parse(raw));

        string Sign(params (string Name, HelperDeviceReading Reading)[] devices) =>
            HelperEvaluationContextBuilder.TypingSignature(devices.ToDictionary(d => d.Name, d => d.Reading, StringComparer.Ordinal));

        var baseline = Sign(("Lamp", Reading("{}", "light.isOn")), ("Fan", Reading("{}", "fan.speed")));

        Sign(("Fan", Reading("{\"a\":1}", "fan.speed")), ("Lamp", Reading("{\"b\":2}", "light.isOn"))).Should().Be(baseline);
        Sign(("Lamp", Reading("{}", "light.isOn", "light.brightness")), ("Fan", Reading("{}", "fan.speed"))).Should().NotBe(baseline);
        Sign(("Lamp", Reading("{}", "light.isOn"))).Should().NotBe(baseline);
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }

    private sealed class SourceNumber : IHelperResolver
    {
        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(paths.ToDictionary(
                path => path,
                path => path.Segments is ["source"] ? new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number") : NamespacePathCheckAnswer.No));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)3d));
    }
}

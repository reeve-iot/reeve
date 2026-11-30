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
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperTypedTreeCacheTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private readonly string _databaseName = Guid.NewGuid().ToString("N");
    private readonly HelperTypedTreeCache _cache = new();
    private ServiceProvider _services = null!;
    private HelperEvaluationWorker _worker = null!;

    public ValueTask InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
            .AddSingleton<IHelperResolver>(new SourceNumber())
            .BuildServiceProvider();
        _worker = new HelperEvaluationWorker(
            Substitute.For<IHelperEvaluationQueue>(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new FixedClock(Now),
            Options.Create(new HelpersOptions()),
            new InlineConfigActionRunner(),
            HelperWorkerTestGraphs.Empty(new FixedClock(Now), Substitute.For<IHelperEvaluationQueue>()),
            new ServingReplicaPhase(),
            _cache,
            HomeConfigs.Default,
            NullLogger<HelperEvaluationWorker>.Instance);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    private ReeveDbContext Open() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);

    private async Task<Guid> SeedAsync(string body, string resultType)
    {
        var id = Guid.NewGuid();
        await using var db = Open();
        var helper = new Helper(id, HelperType.ExpressionDerived, "derived", "derived", "null", "{}", null, Guid.NewGuid(), Now,
            resultType: resultType);
        helper.SetExpression(body, 0, Now);
        db.Helpers.Add(helper);
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<string?> EvaluateAsync(Guid id)
    {
        await _worker.ProcessRequestForTestAsync(new HelperEvaluationRequest(id, HelperTriggerSource.Device, Now), CancellationToken.None);
        await using var read = Open();
        return (await read.Helpers.AsNoTracking().SingleAsync(h => h.Id == id)).ValueJson;
    }

    [Fact]
    public async Task An_unchanged_helper_evaluates_over_the_tree_it_already_has()
    {
        var id = await SeedAsync("1 + 2", "Int");
        (await EvaluateAsync(id)).Should().Be("3");
        var first = _cache.HeldFor(id);

        (await EvaluateAsync(id)).Should().Be("3");

        first.Should().NotBeNull();
        _cache.HeldFor(id).Should().BeSameAs(first);
    }

    [Fact]
    public async Task An_edited_body_is_typed_again_and_evaluates_as_edited()
    {
        var id = await SeedAsync("1 + 2", "Int");
        await EvaluateAsync(id);
        var first = _cache.HeldFor(id);
        await using (var db = Open())
        {
            var helper = await db.Helpers.SingleAsync(h => h.Id == id);
            helper.SetExpression("5 + 6", 0, Now);
            await db.SaveChangesAsync();
        }

        (await EvaluateAsync(id)).Should().Be("11");

        _cache.HeldFor(id).Should().NotBeSameAs(first).And.NotBeNull();
    }

    [Fact]
    public async Task A_helper_that_no_longer_exists_loses_its_tree_when_its_request_is_processed()
    {
        var id = await SeedAsync("1 + 2", "Int");
        await EvaluateAsync(id);
        await using (var db = Open())
        {
            db.Helpers.Remove(await db.Helpers.SingleAsync(h => h.Id == id));
            await db.SaveChangesAsync();
        }

        await _worker.ProcessRequestForTestAsync(new HelperEvaluationRequest(id, HelperTriggerSource.Device, Now), CancellationToken.None);

        _cache.HeldFor(id).Should().BeNull();
    }

    [Fact]
    public async Task A_helper_is_typed_again_when_its_device_stops_declaring_the_key_it_reads()
    {
        var sourceId = await SeedLampAsync("light.isOn", "light.brightness");
        var id = await SeedAsync("${device.Lamp.light.brightness}", "Number?");
        await EvaluateAsync(id);
        var first = _cache.HeldFor(id);
        first.Should().NotBeNull();
        await using (var db = Open())
        {
            db.DeviceCurrentStates.Remove(await db.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == sourceId));
            await db.SaveChangesAsync();
            db.DeviceCurrentStates.Add(LampState(sourceId, "light.isOn"));
            await db.SaveChangesAsync();
        }

        await EvaluateAsync(id);

        _cache.HeldFor(id).Should().BeNull();
        await using var read = Open();
        (await read.Helpers.AsNoTracking().SingleAsync(h => h.Id == id)).LastEvaluationStatus
            .Should().Be(HelperEvaluationStatus.UnresolvedReference);
    }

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
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Now));
        await db.SaveChangesAsync();
        db.DeviceCurrentStates.Add(LampState(source.Id, declared));
        await db.SaveChangesAsync();
        return source.Id;
    }

    [Fact]
    public async Task A_helper_that_reads_another_helper_is_typed_on_every_pass()
    {
        var id = await SeedAsync("${helper.source} + 1", "Number");
        (await EvaluateAsync(id)).Should().Be("4");

        _cache.HeldFor(id).Should().BeNull();
    }

    [Fact]
    public async Task A_helper_that_is_refused_holds_no_tree()
    {
        var id = await SeedAsync("1 + 2", "String");
        await EvaluateAsync(id);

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
                System.Text.Json.JsonDocument.Parse(raw).RootElement);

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

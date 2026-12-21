using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;
using static Reeve.Infrastructure.Tests.Automations.Blocks.PropertyBlockTestSupport;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitForPropertyBlockTests
{
    private readonly Guid deviceId = Guid.NewGuid();
    private readonly IWorkflowBlockExpressions expressions = Substitute.For<IWorkflowBlockExpressions>();

    private static readonly IReadOnlyDictionary<string, object?> PredicateConfig =
        new Dictionary<string, object?> { ["Predicate"] = "expr:true" };

    private CanonicalContracts.LightDevice Light(bool isOn = true, int? brightness = null) =>
        new(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: isOn, Brightness: brightness);

    private void PredicateAnswers(bool answer) =>
        expressions.Evaluate("Predicate", Arg.Any<IReadOnlyDictionary<string, object?>>()).Returns(answer);

    private Task<IReadOnlyDictionary<string, object?>> Run(
        ReeveDbContext db, string key, object? timeoutSeconds = null, bool withTimeout = false,
        IReadOnlyDictionary<string, ClosedPortType>? types = null)
    {
        var inputs = new Dictionary<string, object?>(Target(deviceId, key));
        if (withTimeout)
            inputs["TimeoutSeconds"] = timeoutSeconds;
        return new WaitForPropertyBlock(TimeProvider.System).ExecuteAsync(inputs, Context(db, expressions: expressions, types: types), CancellationToken.None);
    }

    private static async Task<SuspendResult> Parks(Func<Task> run)
    {
        var parked = await run.Should().ThrowAsync<WorkflowSuspendException>();
        return parked.Which.SuspendResult;
    }

    [Fact]
    public async Task A_device_the_workflow_owner_may_not_view_is_answered_as_not_found_without_parking()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: false));
        var context = Context(db, expressions: expressions, hiddenFromOwner: [deviceId]);

        var act = () => new WaitForPropertyBlock(TimeProvider.System).ExecuteAsync(Target(deviceId, "light.isOn"), context, CancellationToken.None);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
        expressions.DidNotReceiveWithAnyArgs().Evaluate(default!, default!);
    }

    [Fact]
    public async Task A_value_that_already_satisfies_the_predicate_answers_satisfied_without_parking()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: true));
        PredicateAnswers(true);

        var result = await Run(db, "light.isOn");

        result["Outcome"].Should().Be("satisfied");
        result["Value"].Should().Be(true);
        expressions.Received(1).Evaluate("Predicate",
            Arg.Is<IReadOnlyDictionary<string, object?>>(v => v.Count == 1 && Equals(v["value"], true)));
    }

    [Fact]
    public async Task A_token_set_that_already_satisfies_answers_its_tokens_in_the_compiled_output_type()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, new CanonicalContracts.VacuumDevice(deviceId, "ext-vac", "Robot", Online: true, LastUpdateUtc: Now)
        {
            SelectedAreas = ["Kitchen"],
        });
        PredicateAnswers(true);
        var types = TypesOf(new WaitForPropertyBlockFactory(TimeProvider.System), "Collection<String>", config: PredicateConfig);

        var result = await Run(db, "vacuum.selectedAreas", types: types);

        result["Value"].Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().Equal("Kitchen");
        types["Value"].ClrType.IsInstanceOfType(result["Value"]).Should().BeTrue();
    }

    [Fact]
    public async Task A_value_that_does_not_satisfy_parks_a_predicate_wait_with_the_two_keys_and_the_target_as_host()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(brightness: 30));
        PredicateAnswers(false);
        var before = DateTimeOffset.UtcNow;

        var parked = await Parks(() => Run(db, "light.brightness", 60L, withTimeout: true));

        parked.Kind.Should().Be(WorkflowSuspensionKind.Predicate);
        parked.TimeoutAtUtc.Should().BeOnOrAfter(before.AddSeconds(60)).And.BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(60));
        using var config = JsonDocument.Parse(parked.ConfigJson);
        var root = config.RootElement;
        root.GetProperty("Input").GetString().Should().Be("Predicate");
        var id = deviceId.ToString("D").ToLowerInvariant();
        root.GetProperty("Keys").EnumerateArray().Select(k => k.GetString()).Should().Equal(id, $"{id}/light.brightness");
        var host = root.GetProperty("Host");
        host.EnumerateObject().Select(m => (m.Name, m.Value.GetString())).Should().Equal(("deviceId", id), ("key", "light.brightness"));
        expressions.Received(1).Evaluate("Predicate",
            Arg.Is<IReadOnlyDictionary<string, object?>>(v => Equals(v["value"], 30d)));
    }

    [Fact]
    public async Task The_parked_config_reads_back_as_the_librarys_predicate_wait_config()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: false));
        PredicateAnswers(false);

        var parked = await Parks(() => Run(db, "light.isOn"));

        var config = JsonSerializer.Deserialize<WorkflowPredicateWaitConfig>(parked.ConfigJson)!;
        config.Input.Should().Be("Predicate");
        config.Keys.Should().Equal(deviceId.ToString("D"), $"{deviceId:D}/light.isOn");
    }

    [Fact]
    public async Task A_declared_key_the_state_holds_no_value_for_parks_without_evaluating()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(brightness: null),
            Described(DeviceType.Light, Present("light.isOn", CapabilityKind.Toggle), Present("light.brightness", CapabilityKind.Number)));

        var parked = await Parks(() => Run(db, "light.brightness"));

        parked.Kind.Should().Be(WorkflowSuspensionKind.Predicate);
        expressions.DidNotReceiveWithAnyArgs().Evaluate(default!, default!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_absent_timeout_waits_the_fields_default_of_300_seconds(bool explicitNull)
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(isOn: false));
        PredicateAnswers(false);
        var before = DateTimeOffset.UtcNow;

        var parked = await Parks(() => Run(db, "light.isOn", null, withTimeout: explicitNull));

        parked.TimeoutAtUtc.Should().BeOnOrAfter(before.AddSeconds(300)).And.BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(300));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    public async Task A_timeout_that_is_not_positive_is_refused(long seconds)
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light());

        var act = () => Run(db, "light.isOn", seconds, withTimeout: true);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*TimeoutSeconds*");
    }

    [Fact]
    public async Task An_id_naming_no_device_fails_as_not_found()
    {
        using var db = CreateDb();

        var act = () => Run(db, "light.isOn");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
    }

    [Fact]
    public async Task A_key_no_source_declares_fails_with_its_tu0_code()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light(), Described(DeviceType.Light, Present("light.brightness", CapabilityKind.Number)));

        var act = () => Run(db, "light.isOn");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be("device.capability.missing");
    }

    [Fact]
    public async Task A_key_the_catalogue_gives_no_term_fails_with_its_code()
    {
        using var db = CreateDb();
        SeedDevice(db, deviceId, Light());

        var act = () => Run(db, "light.color");

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue);
    }

    [Theory]
    [InlineData("Boolean", "true", true)]
    [InlineData("Number", "21.5", 21.5)]
    [InlineData("String", "\"locked\"", "locked")]
    public void A_satisfied_outcome_resumes_with_the_value_read_as_the_bound_term(string typeArgument, string valueJson, object expected)
    {
        var types = TypesOf(new WaitForPropertyBlockFactory(TimeProvider.System), typeArgument, config: PredicateConfig);
        using var outcome = JsonDocument.Parse($$"""{"outcome":"satisfied","value":{{valueJson}}}""");

        var outputs = Resumer().ResumedOutputs(outcome.RootElement, Context(CreateDb(), types: types));

        outputs["Outcome"].Should().Be("satisfied");
        outputs["Value"].Should().Be(expected);
    }

    [Fact]
    public void A_satisfied_token_set_resumes_as_its_list()
    {
        var types = TypesOf(new WaitForPropertyBlockFactory(TimeProvider.System), "Collection<String>", config: PredicateConfig);
        using var outcome = JsonDocument.Parse("""{"outcome":"satisfied","value":["Kitchen","Hall"]}""");

        var outputs = Resumer().ResumedOutputs(outcome.RootElement, Context(CreateDb(), types: types));

        outputs["Value"].Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().Equal("Kitchen", "Hall");
    }

    [Fact]
    public void A_timed_out_outcome_resumes_with_no_value()
    {
        var types = TypesOf(new WaitForPropertyBlockFactory(TimeProvider.System), "Boolean", config: PredicateConfig);
        using var outcome = JsonDocument.Parse("""{"outcome":"timed_out"}""");

        var outputs = Resumer().ResumedOutputs(outcome.RootElement, Context(CreateDb(), types: types));

        outputs["Outcome"].Should().Be("timed_out");
        outputs["Value"].Should().BeNull();
    }

    [Theory]
    [InlineData("Boolean")]
    [InlineData("Number")]
    [InlineData("String")]
    [InlineData("Collection<String>")]
    public void A_node_with_a_literal_target_and_a_predicate_compiles_for_every_argument(string typeArgument)
    {
        var result = Compile(new WaitForPropertyBlockFactory(TimeProvider.System), typeArgument, deviceId, "light.isOn", config: PredicateConfig);

        result.Diagnostics.Should().BeEmpty();
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void The_block_parks_is_not_retried_blind_and_builds_its_resumed_outputs()
    {
        var factory = new WaitForPropertyBlockFactory(TimeProvider.System);

        factory.CanSuspend.Should().BeTrue();
        factory.IsIdempotent.Should().BeFalse();
        factory.Create().Should().BeAssignableTo<IWorkflowResumedOutputs>();
    }

    private static IWorkflowResumedOutputs Resumer() => (IWorkflowResumedOutputs)new WaitForPropertyBlockFactory(TimeProvider.System).Create();
}

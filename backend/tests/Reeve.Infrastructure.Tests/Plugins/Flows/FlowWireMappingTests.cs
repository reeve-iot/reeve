using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Flows;

public sealed class FlowWireMappingTests
{
    private static readonly PluginConfigField Field = new("host", "Host", PluginConfigFieldType.Text, true, false, null, null);

    public static TheoryData<ConfigFlowStepMode> StepModes() => [.. Enum.GetValues<ConfigFlowStepMode>()];

    public static TheoryData<ConfigFlowEndReason> EndReasons() => [.. Enum.GetValues<ConfigFlowEndReason>()];

    [Theory]
    [MemberData(nameof(StepModes))]
    public void Every_step_mode_round_trips(ConfigFlowStepMode mode)
    {
        FlowWireMapping.ToSdk(FlowWireMapping.ToWire(mode)).Should().Be(mode);
    }

    [Theory]
    [MemberData(nameof(EndReasons))]
    public void Every_end_reason_round_trips(ConfigFlowEndReason reason)
    {
        FlowWireMapping.ToSdk(FlowWireMapping.ToWire(reason)).Should().Be(reason);
    }

    [Fact]
    public void Every_wire_mode_and_end_reason_has_a_mirror_in_the_sdk()
    {
        foreach (var mode in Enum.GetValues<FlowStepMode>())
        {
            FlowWireMapping.ToWire(FlowWireMapping.ToSdk(mode)).Should().Be(mode);
        }

        foreach (var reason in Enum.GetValues<FlowEndReason>())
        {
            FlowWireMapping.ToWire(FlowWireMapping.ToSdk(reason)).Should().Be(reason);
        }
    }

    [Fact]
    public void A_step_is_read_member_by_member_including_an_oauth2_definition()
    {
        var hints = new Dictionary<string, string> { ["scheme"] = "wifi" };
        var extra = new Dictionary<string, string> { ["audience"] = "api" };
        var wire = new FlowStep(
            "auth",
            "Sign in",
            "Open the provider",
            FlowStepMode.OAuth2,
            [Field],
            "https://provider.example/authorize?state=1",
            1500,
            true,
            new OAuth2Wire("https://provider.example/authorize", "https://provider.example/token", "client", "secret", ["read", "write"], false, extra),
            "kind",
            hints);

        var step = FlowWireMapping.ToSdk(wire);

        step.Id.Should().Be("auth");
        step.Title.Should().Be("Sign in");
        step.Description.Should().Be("Open the provider");
        step.Mode.Should().Be(ConfigFlowStepMode.OAuth2);
        step.Fields.Should().Equal(Field);
        step.OAuthAuthorizationUrl.Should().Be("https://provider.example/authorize?state=1");
        step.PollIntervalMs.Should().Be(1500);
        step.AllowBack.Should().BeTrue();
        step.ClientValueKind.Should().Be("kind");
        step.ClientValueHints.Should().Equal(hints);
        var definition = step.OAuth2Definition!;
        definition.AuthorizationEndpoint.Should().Be(new Uri("https://provider.example/authorize"));
        definition.TokenEndpoint.Should().Be(new Uri("https://provider.example/token"));
        definition.ClientId.Should().Be("client");
        definition.ClientSecret.Should().Be("secret");
        definition.Scopes.Should().Equal("read", "write");
        definition.Pkce.Should().BeFalse();
        definition.AdditionalAuthParams.Should().Equal(extra);
    }

    [Fact]
    public void A_step_without_optional_members_reads_them_as_null()
    {
        var step = FlowWireMapping.ToSdk(new FlowStep("info", "Info", null, FlowStepMode.InfoMessage, null, null, null, false, null, null, null));

        step.Fields.Should().BeNull();
        step.OAuth2Definition.Should().BeNull();
        step.ClientValueHints.Should().BeNull();
    }

    [Fact]
    public void A_step_id_over_the_text_limit_is_refused_naming_the_member_and_no_value()
    {
        var id = new string('s', Reeve.PluginHost.Protocol.Session.PoolCallLimits.MaxErrorMessageLength + 1);
        var read = () => FlowWireMapping.ToSdk(new FlowStep(id, "Info", null, FlowStepMode.InfoMessage, null, null, null, false, null, null, null));

        var failure = read.Should().Throw<PooledPluginCallException>().Which;
        failure.Code.Should().Be(Reeve.PluginHost.Protocol.Session.PoolCallCodes.MalformedResponse);
        failure.Message.Should().Contain("Id").And.NotContain(id);
    }

    [Fact]
    public void A_poll_step_id_over_the_text_limit_is_refused_naming_the_member_and_no_value()
    {
        var id = new string('p', Reeve.PluginHost.Protocol.Session.PoolCallLimits.MaxErrorMessageLength + 1);
        var read = () => FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Poll, null, null, null, id, 500));

        var failure = read.Should().Throw<PooledPluginCallException>().Which;
        failure.Code.Should().Be(Reeve.PluginHost.Protocol.Session.PoolCallCodes.MalformedResponse);
        failure.Message.Should().Contain("StepId").And.NotContain(id);
    }

    [Fact]
    public void A_step_id_at_the_text_limit_is_read_unchanged()
    {
        var id = new string('s', Reeve.PluginHost.Protocol.Session.PoolCallLimits.MaxErrorMessageLength);

        FlowWireMapping.ToSdk(new FlowStep(id, "Info", null, FlowStepMode.InfoMessage, null, null, null, false, null, null, null)).Id.Should().Be(id);
    }

    [Theory]
    [InlineData("not a uri", "https://provider.example/token", "AuthorizationEndpoint")]
    [InlineData("https://provider.example/authorize", "relative/token", "TokenEndpoint")]
    public void An_oauth2_endpoint_that_is_not_absolute_is_refused_naming_the_member_and_no_value(string authorization, string token, string member)
    {
        var wire = new FlowStep(
            "auth", "Sign in", null, FlowStepMode.OAuth2, null, null, null, false,
            new OAuth2Wire(authorization, token, "client", "secret-value", [], true, null), null, null);

        var read = () => FlowWireMapping.ToSdk(wire);

        var failure = read.Should().Throw<PooledPluginCallException>().Which;
        failure.Code.Should().Be(Reeve.PluginHost.Protocol.Session.PoolCallCodes.MalformedResponse);
        failure.Message.Should().Contain(member).And.NotContain("secret-value").And.NotContain("relative/token").And.NotContain("not a uri");
    }

    [Fact]
    public void Each_result_kind_is_read_into_its_sdk_result()
    {
        var step = new FlowStep("next", "Next", null, FlowStepMode.Form, [Field], null, null, false, null, null, null);

        FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Next, step, null, null, null, null))
            .Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be("next");
        FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Retry, null, null, "again", null, null))
            .Should().Be(new ConfigFlowResult.Retry("again"));
        FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Error, null, null, "broken", null, null))
            .Should().Be(new ConfigFlowResult.Error("broken"));
        FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Poll, null, null, null, "wait", 750))
            .Should().Be(new ConfigFlowResult.Poll("wait", 750));
        FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Finish, null, new Dictionary<string, JsonElement> { ["host"] = PluginValues.ToElement("h") }, null, null, null))
            .Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig.Should().Equal(new Dictionary<string, object?> { ["host"] = "h" });
    }

    [Fact]
    public void Finish_values_come_back_as_the_shapes_json_carries()
    {
        var values = new Dictionary<string, JsonElement>
        {
            ["text"] = PluginValues.ToElement("value"),
            ["yes"] = PluginValues.ToElement(true),
            ["no"] = PluginValues.ToElement(false),
            ["nothing"] = PluginValues.ToElement<string?>(null),
            ["integer"] = PluginValues.ToElement(42),
            ["long"] = PluginValues.ToElement(9_000_000_000L),
            ["whole decimal"] = PluginValues.ToElement(7m),
            ["fractional decimal"] = PluginValues.ToElement(1.5m),
            ["double"] = PluginValues.ToElement(2.25d),
            ["object"] = PluginValues.ToElement(new Dictionary<string, int> { ["a"] = 1 }),
            ["array"] = PluginValues.ToElement(new[] { 1, 2 }),
        };

        var config = ((ConfigFlowResult.Finish)FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Finish, null, values, null, null, null))).FinalConfig;

        config["text"].Should().Be("value");
        config["yes"].Should().Be(true);
        config["no"].Should().Be(false);
        config["nothing"].Should().BeNull();
        config["integer"].Should().BeOfType<long>().Which.Should().Be(42);
        config["long"].Should().BeOfType<long>().Which.Should().Be(9_000_000_000L);
        config["whole decimal"].Should().BeOfType<long>().Which.Should().Be(7);
        config["fractional decimal"].Should().BeOfType<double>().Which.Should().Be(1.5);
        config["double"].Should().BeOfType<double>().Which.Should().Be(2.25);
        config["object"].Should().BeOfType<JsonElement>().Which.GetProperty("a").GetInt32().Should().Be(1);
        config["array"].Should().BeOfType<JsonElement>().Which.GetArrayLength().Should().Be(2);
    }

    [Theory]
    [InlineData(FlowResultKind.Next)]
    [InlineData(FlowResultKind.Finish)]
    [InlineData(FlowResultKind.Retry)]
    [InlineData(FlowResultKind.Error)]
    [InlineData(FlowResultKind.Poll)]
    public void A_result_without_the_member_its_kind_needs_is_refused(FlowResultKind kind)
    {
        var read = () => FlowWireMapping.ToSdk(new FlowResultWire(kind, null, null, null, null, null));

        var failure = read.Should().Throw<PooledPluginCallException>().Which;
        failure.Code.Should().Be(Reeve.PluginHost.Protocol.Session.PoolCallCodes.MalformedResponse);
        failure.Message.Should().Contain(kind.ToString());
    }

    [Fact]
    public void A_poll_result_without_its_interval_is_refused()
    {
        var read = () => FlowWireMapping.ToSdk(new FlowResultWire(FlowResultKind.Poll, null, null, null, "wait", null));

        read.Should().Throw<PooledPluginCallException>().Which.Message.Should().Contain("IntervalMs");
    }

    [Fact]
    public void Answers_cross_as_json_for_strings_nulls_and_json_elements()
    {
        var element = PluginValues.ToElement(new[] { 1, 2 });

        var carried = FlowWireMapping.Answers(new Dictionary<string, object?> { ["text"] = "value", ["none"] = null, ["list"] = element });

        carried["text"].GetString().Should().Be("value");
        carried["none"].ValueKind.Should().Be(JsonValueKind.Null);
        carried["list"].GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void Carried_answers_and_prior_answers_are_read_without_regard_to_case()
    {
        var context = new ConfigFlowContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginTypeId = "type",
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["first"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Host"] = "h" },
            },
            HostServices = NSubstitute.Substitute.For<IPluginHostServices>(),
        };

        var carried = FlowWireMapping.Answers(new Dictionary<string, object?> { ["Host"] = "value" });
        var wire = FlowWireMapping.ToWire(context);

        carried["host"].GetString().Should().Be("value");
        wire.PriorStepAnswers["first"]["HOST"].GetString().Should().Be("h");
    }

    [Fact]
    public void An_answer_of_another_clr_type_is_refused_naming_the_key()
    {
        var carry = () => FlowWireMapping.Answers(new Dictionary<string, object?> { ["port"] = 8080 });

        carry.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'port'").And.Contain("System.Int32");
    }

    [Fact]
    public void Prior_step_answers_are_carried_by_the_same_rule()
    {
        var context = new ConfigFlowContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginTypeId = "type",
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["first"] = new Dictionary<string, object?> { ["flag"] = true } },
            HostServices = NSubstitute.Substitute.For<IPluginHostServices>(),
        };

        var carry = () => FlowWireMapping.ToWire(context);

        carry.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'flag'").And.Contain("System.Boolean");
    }

    [Fact]
    public void A_context_crosses_with_its_oauth_result_and_pending_instance()
    {
        var pending = Guid.NewGuid();
        var expires = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var context = new ConfigFlowContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginTypeId = "type",
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["first"] = new Dictionary<string, object?> { ["host"] = "h" } },
            HostServices = NSubstitute.Substitute.For<IPluginHostServices>(),
            OAuth = new OAuthCallbackResult("access", "refresh", expires, "scope"),
            PendingPluginInstanceId = pending,
        };

        var wire = FlowWireMapping.ToWire(context);

        wire.FlowId.Should().Be("flow");
        wire.UserId.Should().Be(context.UserId);
        wire.PendingPluginInstanceId.Should().Be(pending);
        wire.OAuth.Should().Be(new OAuthWire("access", "refresh", expires, "scope"));
        wire.PriorStepAnswers["first"]["host"].GetString().Should().Be("h");
    }
}

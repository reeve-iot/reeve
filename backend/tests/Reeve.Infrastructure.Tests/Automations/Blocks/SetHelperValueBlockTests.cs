using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Blocks;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class SetHelperValueBlockTests
{
    private static HelperDto Helper(Guid id, string valueJson) =>
        new(id, "Generic", "name", "Display", valueJson, "{}", null, default, default);

    private static (WorkflowBlockContext ctx, IHelperService svc) Setup()
    {
        var svc = Substitute.For<IHelperService>();
        svc.SetValueAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Helper(ci.Arg<Guid>(), ci.ArgAt<string>(1)));
        var sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(IHelperService)).Returns(svc);
        var ctx = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = Substitute.For<ILogger>(),
            Services = sp,
        };
        return (ctx, svc);
    }

    private static Task<IReadOnlyDictionary<string, object?>> Run(
        IDictionary<string, object?> inputs, WorkflowBlockContext ctx) =>
        new SetHelperValueBlock().ExecuteAsync(
            new Dictionary<string, object?>(inputs), ctx, CancellationToken.None);

    private static async Task<string> CapturedJson(IDictionary<string, object?> inputs)
    {
        var (ctx, svc) = Setup();
        string? captured = null;
        svc.SetValueAsync(Arg.Any<Guid>(), Arg.Do<string>(s => captured = s), Arg.Any<CancellationToken>())
            .Returns(ci => Helper(ci.Arg<Guid>(), ci.ArgAt<string>(1)));
        await Run(inputs, ctx);
        return captured!;
    }

    private static readonly string AnyHelper = Guid.NewGuid().ToString("D");

    [Fact]
    public async Task Throws_when_HelperId_missing()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["Value"] = true }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*HelperId*");
    }

    [Theory]
    [InlineData("nope")]
    [InlineData(null)]
    public async Task Throws_when_HelperId_names_no_id(string? helperId)
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["HelperId"] = helperId, ["Value"] = true }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*HelperId*");
    }

    [Fact]
    public async Task Throws_when_Value_key_absent()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["HelperId"] = AnyHelper }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Value is required*");
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public async Task A_Boolean_is_written_as_a_JSON_boolean(bool value, string expected)
    {
        var json = await CapturedJson(new Dictionary<string, object?> { ["HelperId"] = AnyHelper, ["Value"] = value });
        json.Should().Be(expected);
    }

    [Theory]
    [InlineData(21.5, "21.5")]
    [InlineData(0.1, "0.1")]
    [InlineData(-3d, "-3")]
    public async Task A_Number_is_written_as_its_round_trip_JSON_number(double value, string expected)
    {
        var json = await CapturedJson(new Dictionary<string, object?> { ["HelperId"] = AnyHelper, ["Value"] = value });
        json.Should().Be(expected);
        JsonDocument.Parse(json).RootElement.GetDouble().Should().Be(value);
    }

    [Fact]
    public async Task An_Int_is_written_as_a_JSON_integer()
    {
        var json = await CapturedJson(new Dictionary<string, object?> { ["HelperId"] = AnyHelper, ["Value"] = 1_767_225_600L });
        json.Should().Be("1767225600");
    }

    [Fact]
    public async Task A_null_value_is_written_as_JSON_null()
    {
        var json = await CapturedJson(new Dictionary<string, object?> { ["HelperId"] = AnyHelper, ["Value"] = null });
        json.Should().Be("null");
    }

    [Fact]
    public async Task Maps_service_result_to_outputs()
    {
        var (ctx, svc) = Setup();
        var id = Guid.NewGuid();
        svc.SetValueAsync(id, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Helper(id, "true"));

        var outputs = await Run(new Dictionary<string, object?> { ["HelperId"] = id.ToString("D"), ["Value"] = true }, ctx);

        outputs["HelperId"].Should().BeOfType<string>().Which.Should().Be(id.ToString("D"));
        outputs["ValueJson"].Should().Be("true");
    }

    [Fact]
    public void The_value_is_of_the_type_argument_and_the_helper_is_a_field_only()
    {
        var factory = new SetHelperValueBlockFactory();

        factory.TypeParameters.Select(p => p.Name).Should().Equal("T");
        factory.Inputs.Should().ContainSingle().Which.Type.Should().Be(PortValueType.OfDeclaration("$T"));
        factory.ConfigurationSchema.Should().Contain(f => f.Name == "HelperId" && f.Required);
    }
}

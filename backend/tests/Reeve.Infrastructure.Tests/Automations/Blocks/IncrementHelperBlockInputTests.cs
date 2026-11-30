using System;
using System.Collections.Generic;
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

public sealed class IncrementHelperBlockInputTests
{
    private static HelperDto Helper(Guid id, string valueJson) =>
        new(id, "Counter", "name", "Display", valueJson, "{}", null, default, default);

    private static (WorkflowBlockContext ctx, IHelperService svc) Setup()
    {
        var svc = Substitute.For<IHelperService>();
        svc.IncrementAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(ci => Helper(ci.Arg<Guid>(), "0"));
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
        new IncrementHelperBlock().ExecuteAsync(
            new Dictionary<string, object?>(inputs), ctx, CancellationToken.None);

    private static async Task<long> CapturedDelta(IDictionary<string, object?> inputs)
    {
        var (ctx, svc) = Setup();
        long captured = long.MinValue + 1;
        svc.IncrementAsync(Arg.Any<Guid>(), Arg.Do<long>(d => captured = d), Arg.Any<CancellationToken>())
            .Returns(ci => Helper(ci.Arg<Guid>(), "0"));
        await Run(inputs, ctx);
        return captured;
    }

    [Fact]
    public async Task Valid_integer_delta_does_not_throw_and_is_forwarded_exactly()
    {
        var id = Guid.NewGuid();
        var delta = await CapturedDelta(
            new Dictionary<string, object?> { ["HelperId"] = id.ToString(), ["Delta"] = 7L });

        delta.Should().Be(7L);
    }

    [Fact]
    public async Task Invalid_present_delta_throws_and_does_not_default_to_one()
    {
        var (ctx, svc) = Setup();
        var act = () => Run(
            new Dictionary<string, object?> { ["HelperId"] = Guid.NewGuid().ToString(), ["Delta"] = "not-a-number" }, ctx);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Delta*");
        await svc.DidNotReceive().IncrementAsync(Arg.Any<Guid>(), 1L, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Outputs_carry_service_result_id_and_value_json()
    {
        var (ctx, svc) = Setup();
        var id = Guid.NewGuid();
        svc.IncrementAsync(id, 1L, Arg.Any<CancellationToken>())
            .Returns(Helper(id, "123"));

        var outputs = await Run(new Dictionary<string, object?> { ["HelperId"] = id.ToString() }, ctx);

        outputs["HelperId"].Should().BeOfType<string>().Which.Should().Be(id.ToString("D"));
        outputs["ValueJson"].Should().Be("123");
    }
}

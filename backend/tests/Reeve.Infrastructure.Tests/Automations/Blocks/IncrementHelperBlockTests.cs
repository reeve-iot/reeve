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

public sealed class IncrementHelperBlockTests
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

    [Fact]
    public async Task Throws_when_HelperId_missing()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?>(), ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*HelperId is required*");
    }

    [Fact]
    public async Task Throws_when_HelperId_null()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["HelperId"] = null }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*HelperId is required*");
    }

    [Fact]
    public async Task Throws_when_HelperId_not_a_guid()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["HelperId"] = "not-a-guid" }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*HelperId must be a string representation of a Guid*");
    }

    [Fact]
    public async Task Accepts_guid_as_string_and_calls_service()
    {
        var (ctx, svc) = Setup();
        var id = Guid.NewGuid();

        await Run(new Dictionary<string, object?> { ["HelperId"] = id.ToString() }, ctx);

        await svc.Received(1).IncrementAsync(id, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Defaults_delta_to_one_when_absent()
    {
        var (ctx, svc) = Setup();
        var id = Guid.NewGuid();

        await Run(new Dictionary<string, object?> { ["HelperId"] = id.ToString() }, ctx);

        await svc.Received(1).IncrementAsync(id, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Defaults_delta_to_one_when_present_but_null()
    {
        var (ctx, svc) = Setup();
        var id = Guid.NewGuid();

        await Run(new Dictionary<string, object?> { ["HelperId"] = id.ToString(), ["Delta"] = null }, ctx);

        await svc.Received(1).IncrementAsync(id, 1, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(7L)]
    [InlineData(-4L)]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public async Task Forwards_the_Int_delta_unchanged(long delta)
    {
        var (ctx, svc) = Setup();
        var id = Guid.NewGuid();

        await Run(new Dictionary<string, object?> { ["HelperId"] = id.ToString(), ["Delta"] = delta }, ctx);

        await svc.Received(1).IncrementAsync(id, delta, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(5)]
    [InlineData((short)3)]
    [InlineData(9.0d)]
    [InlineData(1.5d)]
    [InlineData(2.0f)]
    [InlineData("12")]
    [InlineData("abc")]
    public async Task Refuses_a_delta_that_is_not_the_Int_clr_type(object delta)
    {
        var (ctx, svc) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["HelperId"] = Guid.NewGuid().ToString(), ["Delta"] = delta }, ctx);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Delta must be an Int*");
        await svc.DidNotReceive().IncrementAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refuses_a_HelperId_that_is_not_a_string()
    {
        var (ctx, svc) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["HelperId"] = Guid.NewGuid() }, ctx);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*HelperId must be a string*");
        await svc.DidNotReceive().IncrementAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Maps_service_result_to_outputs()
    {
        var (ctx, svc) = Setup();
        var id = Guid.NewGuid();
        svc.IncrementAsync(id, 1, Arg.Any<CancellationToken>()).Returns(Helper(id, "42"));

        var outputs = await Run(new Dictionary<string, object?> { ["HelperId"] = id.ToString() }, ctx);

        outputs["HelperId"].Should().BeOfType<string>().Which.Should().Be(id.ToString("D"));
        outputs["ValueJson"].Should().Be("42");
    }
}

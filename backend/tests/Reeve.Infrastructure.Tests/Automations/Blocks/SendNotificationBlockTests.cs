using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class SendNotificationBlockTests
{
    private static (WorkflowBlockContext ctx, IAutomationNotificationService svc) Setup()
    {
        var svc = Substitute.For<IAutomationNotificationService>();
        var sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(IAutomationNotificationService)).Returns(svc);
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
        new SendNotificationBlock().ExecuteAsync(
            new Dictionary<string, object?>(inputs), ctx, CancellationToken.None);

    [Fact]
    public async Task Throws_when_Title_missing()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["Message"] = "m" }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Title is required*");
    }

    [Fact]
    public async Task Throws_when_Title_not_a_string()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["Title"] = 123, ["Message"] = "m" }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Title is required*");
    }

    [Fact]
    public async Task Throws_when_Message_missing()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["Title"] = "t" }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Message is required*");
    }

    [Fact]
    public async Task Throws_when_Message_not_a_string()
    {
        var (ctx, _) = Setup();
        var act = () => Run(new Dictionary<string, object?> { ["Title"] = "t", ["Message"] = 9 }, ctx);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Message is required*");
    }

    [Fact]
    public async Task Sends_with_info_level_by_default()
    {
        var (ctx, svc) = Setup();

        await Run(new Dictionary<string, object?> { ["Title"] = "T", ["Message"] = "M" }, ctx);

        await svc.Received(1).SendNotificationAsync(ctx.UserId, "T", "M", "info", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Passes_explicit_level_through()
    {
        var (ctx, svc) = Setup();

        await Run(new Dictionary<string, object?> { ["Title"] = "T", ["Message"] = "M", ["Level"] = "warning" }, ctx);

        await svc.Received(1).SendNotificationAsync(ctx.UserId, "T", "M", "warning", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Defaults_to_info_when_Level_present_but_null()
    {
        var (ctx, svc) = Setup();

        await Run(new Dictionary<string, object?> { ["Title"] = "T", ["Message"] = "M", ["Level"] = null }, ctx);

        await svc.Received(1).SendNotificationAsync(ctx.UserId, "T", "M", "info", null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Defaults_to_info_when_Level_is_blank(string configured)
    {
        var (ctx, svc) = Setup();

        await Run(new Dictionary<string, object?> { ["Title"] = "T", ["Message"] = "M", ["Level"] = configured }, ctx);

        await svc.Received(1).SendNotificationAsync(ctx.UserId, "T", "M", "info", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Defaults_to_info_when_Level_not_a_string()
    {
        var (ctx, svc) = Setup();

        await Run(new Dictionary<string, object?> { ["Title"] = "T", ["Message"] = "M", ["Level"] = 5 }, ctx);

        await svc.Received(1).SendNotificationAsync(ctx.UserId, "T", "M", "info", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Returns_empty_output()
    {
        var (ctx, _) = Setup();

        var outputs = await Run(new Dictionary<string, object?> { ["Title"] = "T", ["Message"] = "M" }, ctx);

        outputs.Should().BeEmpty();
    }

    [Fact]
    public void Factory_exposes_Title_Message_Level_as_editable_config_fields()
    {
        var schema = new SendNotificationBlockFactory().ConfigurationSchema;

        schema.Select(f => f.Name).Should().BeEquivalentTo(new[] { "Title", "Message", "Level" });
    }

    [Fact]
    public void Factory_config_fields_are_not_required_so_wired_inputs_are_not_falsely_flagged()
    {
        var factory = new SendNotificationBlockFactory();

        factory.ConfigurationSchema.Should().NotBeEmpty().And.OnlyContain(f => !f.Required);
        factory.Inputs.Where(i => i.Name is "Title" or "Message").Should().NotBeEmpty().And.OnlyContain(i => i.IsRequired);
    }
}

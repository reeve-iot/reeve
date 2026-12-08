using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Automations;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Api.Tests.Controllers;

public sealed class ExpressionsControllerAuthorizationTests
{
    private static readonly Guid UserId = Guid.Parse("c3c3c3c3-3333-4333-8333-333333333333");

    [Theory]
    [InlineData(ExpressionsController.HelperScope, PermissionCodes.HelpersManage, true)]
    [InlineData(ExpressionsController.HelperScope, PermissionCodes.AutomationsManage, false)]
    [InlineData(ExpressionsController.HelperScope, PermissionCodes.DashboardsView, false)]
    [InlineData("global", PermissionCodes.AutomationsManage, true)]
    [InlineData("global", PermissionCodes.HelpersManage, false)]
    [InlineData(null, PermissionCodes.DevicesView, false)]
    public async Task The_context_schema_answers_only_an_author_of_its_scope(string? scope, string heldPermission, bool answered)
    {
        var helperSchema = Substitute.For<IHelperExpressionSchemaProvider>();
        helperSchema.GetHelperSchemaAsync(UserId, Arg.Any<CancellationToken>())
            .Returns([new ExpressionContextSchemaNode("helper", "namespace", null)]);
        var controller = CreateController(helperSchema, heldPermission);

        var result = await controller.GetContextSchema(scope, CancellationToken.None);

        if (answered)
        {
            result.Result.Should().BeOfType<OkObjectResult>();
        }
        else
        {
            result.Result.Should().BeOfType<ForbidResult>();
            await helperSchema.DidNotReceiveWithAnyArgs().GetHelperSchemaAsync(default, default);
        }
    }

    private static ExpressionsController CreateController(IHelperExpressionSchemaProvider helperSchema, string heldPermission)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call => call.ArgAt<string>(2) == heldPermission ? AuthorizationResult.Success() : AuthorizationResult.Failed());

        return new ExpressionsController(Substitute.For<IWorkflowService>(), helperSchema, authorization)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                },
            },
        };
    }
}

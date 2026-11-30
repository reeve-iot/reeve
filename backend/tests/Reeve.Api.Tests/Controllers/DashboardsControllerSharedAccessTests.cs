using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Dashboard;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Controllers;

public sealed class DashboardsControllerSharedAccessTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_tab_list_resolves_shared_dashboards_only_for_a_caller_who_may_view_them(bool viewsShared)
    {
        var dashboards = Substitute.For<IDashboardService>();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), PermissionCodes.DashboardsView)
            .Returns(viewsShared ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        var controller = new DashboardsController(dashboards, authorization)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
                },
            },
        };

        await controller.GetTabConfig(CancellationToken.None);

        await dashboards.Received(1).GetTabConfigAsync(UserId, viewsShared, Arg.Any<CancellationToken>());
    }
}

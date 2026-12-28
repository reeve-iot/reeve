using AwesomeAssertions;
using Reeve.Application.Authorization;
using Reeve.Domain.Permissions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authorization;

public sealed class IntegrationAuthorizationTests
{
    [Theory]
    [InlineData(IntegrationAccess.View, new[] { PermissionCodes.IntegrationsView })]
    [InlineData(IntegrationAccess.Manage, new[] { PermissionCodes.IntegrationsManage })]
    [InlineData(IntegrationAccess.Manage, new[] { PermissionCodes.IntegrationsView, PermissionCodes.IntegrationsManage })]
    public async Task A_holder_of_either_code_may_view_and_learns_how_far_it_reaches(
        IntegrationAccess expected, string[] held)
    {
        var access = await PermissionHolder.Of(held).EnsureMayViewIntegrationsAsync(Guid.NewGuid());

        access.Should().Be(expected);
    }

    [Theory]
    [InlineData(PermissionCodes.IntegrationsRead)]
    [InlineData(PermissionCodes.DevicesManage)]
    public async Task A_holder_of_neither_code_may_not_view(string held)
    {
        var act = () => PermissionHolder.Of(held).EnsureMayViewIntegrationsAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }
}

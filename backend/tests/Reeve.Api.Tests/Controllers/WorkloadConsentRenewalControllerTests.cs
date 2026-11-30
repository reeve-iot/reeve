using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Controllers;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadConsentRenewalControllerTests
{
    public static TheoryData<string, string[], bool> Callers => new()
    {
        { nameof(WorkloadConsentRenewalController.Renew), [PermissionCodes.IntegrationsManage], false },
        { nameof(WorkloadConsentRenewalController.Renew), [PermissionCodes.WorkloadsApprove], false },
        { nameof(WorkloadConsentRenewalController.Renew), [PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove], true },
        { nameof(WorkloadConsentRenewalController.Get), [PermissionCodes.IntegrationsManage], true },
        { nameof(WorkloadConsentRenewalController.Get), [PermissionCodes.IntegrationsRead], false },
    };

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task Consenting_needs_workloads_approve_on_top_of_integrations_manage(string action, string[] held, bool allowed)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(ReeveAuthorizationPolicies.Add);
        var authorization = services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            .. held.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)),
        ];
        var user = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));

        var results = new List<bool>();
        foreach (var policy in PoliciesOn(action))
        {
            results.Add((await authorization.AuthorizeAsync(user, null, policy)).Succeeded);
        }

        results.Should().NotBeEmpty();
        results.All(succeeded => succeeded).Should().Be(allowed);
    }

    private static IEnumerable<string> PoliciesOn(string action)
    {
        var controller = typeof(WorkloadConsentRenewalController);
        var method = controller.GetMethod(action)!;
        return controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(method.GetCustomAttributes<AuthorizeAttribute>(inherit: false))
            .Select(attribute => attribute.Policy!)
            .ToList();
    }
}

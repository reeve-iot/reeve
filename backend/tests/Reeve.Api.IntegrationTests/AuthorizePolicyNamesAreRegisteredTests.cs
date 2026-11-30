using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AuthorizePolicyNamesAreRegisteredTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task Every_policy_named_by_a_controller_resolves()
    {
        var names = PolicyNamesUsedByControllers();
        names.Should().NotBeEmpty("the reflection walk itself must not be the thing that is broken");

        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();

        var unresolved = new List<string>();
        foreach (var name in names)
        {
            if (await provider.GetPolicyAsync(name) is null)
            {
                unresolved.Add(name);
            }
        }

        unresolved.Should().BeEmpty(
            "an [Authorize(Policy = …)] naming an unregistered policy throws at request time — the endpoint "
            + "returns 500 to every caller, authorised or not. Register it in "
            + "ServiceCollectionExtensions.AddAuthorization.");
    }

    [Fact]
    public async Task Devices_manage_policy_is_registered()
    {
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();

        var policy = await provider.GetPolicyAsync(Reeve.Domain.Permissions.PermissionCodes.DevicesManage);

        policy.Should().NotBeNull(
            "the physical-device rename and delete endpoints carry [Authorize(Policy = devices.manage)]; "
            + "an unregistered policy makes them answer 500 to every caller instead of 403 to the wrong one");
    }

    private static IReadOnlyCollection<string> PolicyNamesUsedByControllers()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);

        var controllers = typeof(Program).Assembly
            .GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract);

        foreach (var controller in controllers)
        {
            foreach (var attribute in controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            {
                if (!string.IsNullOrWhiteSpace(attribute.Policy)) names.Add(attribute.Policy);
            }

            foreach (var method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                foreach (var attribute in method.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
                {
                    if (!string.IsNullOrWhiteSpace(attribute.Policy)) names.Add(attribute.Policy);
                }
            }
        }

        return names;
    }
}

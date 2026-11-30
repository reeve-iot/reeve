using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Reeve.Api.Controllers;
using Reeve.Domain.Permissions;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginReplicaOutcomesControllerAuthorizationTests
{
    [Fact]
    public void The_per_replica_outcomes_are_gated_on_integrations_manage_and_no_action_relaxes_it()
    {
        ClassPolicies(typeof(PluginReplicaOutcomesController)).Should().ContainSingle().Which.Should().Be(PermissionCodes.IntegrationsManage);

        var actions = typeof(PluginReplicaOutcomesController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        actions.Should().NotBeEmpty();
        actions.SelectMany(action => action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false)).Should().BeEmpty();
        actions.SelectMany(action => action.GetCustomAttributes<AuthorizeAttribute>(inherit: false)).Should().BeEmpty(
            "the read rides the class-level gate only");
    }

    [Fact]
    public void The_same_reading_tells_a_differently_gated_controller_apart()
    {
        ClassPolicies(typeof(WorkflowExecutionsController)).Should().ContainSingle().Which.Should().Be(PermissionCodes.AuditView);
    }

    private static List<string?> ClassPolicies(Type controller) =>
        controller.GetCustomAttributes<AuthorizeAttribute>(inherit: false).Select(attribute => attribute.Policy).ToList();
}

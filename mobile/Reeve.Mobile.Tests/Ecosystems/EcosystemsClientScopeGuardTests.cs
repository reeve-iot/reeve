using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services.Ecosystems;

namespace Reeve.Mobile.Tests;

public sealed class EcosystemsClientScopeGuardTests
{
    private static readonly string[] ForbiddenRouteTokens = ["rotate", "fabrics"];

    [Fact]
    public void The_client_surface_names_neither_the_code_reissue_nor_the_fabric_removal_operation()
    {
        var members = typeof(IEcosystemsApiClient)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .Concat(typeof(EcosystemsApiClient)
                .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(m => m.Name))
            .ToList();

        members.Should().NotBeEmpty("the client must actually expose operations for this guard to mean anything");

        foreach (var token in ForbiddenRouteTokens)
        {
            members.Should().NotContain(
                name => name.Contains(token, StringComparison.OrdinalIgnoreCase),
                "no mobile operation may name '{0}' — that operation stays in the web admin. Surface: {1}",
                token,
                string.Join(", ", members));
        }

        typeof(IEcosystemsApiClient).GetMethods().Select(m => m.Name).Should().BeEquivalentTo(
            ["GetCommissioningStateAsync", "OpenCommissioningWindowAsync"],
            "the entry READ and the explicit user-initiated open are the whole client");
    }
}

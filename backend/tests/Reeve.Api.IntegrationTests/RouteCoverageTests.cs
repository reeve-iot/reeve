using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Reeve.Api.IntegrationTests;

public sealed class RouteCoverageTests
{
    private static readonly HashSet<string> ExplicitlyPublicActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "AuthController.Login",
        "AuthController.GetLoginOptions",
        "AuthController.GetOidcProviders",
        "AuthController.CreateOidcChallenge",
        "AuthController.OidcCallback",
        "AuthController.StartOidc",
        "AuthController.ExchangeNativeOidcHandoff",
        "AuthController.ChangeBootstrapPassword",
    };

    [Fact]
    public void AllControllerActions_HaveAnAuthorizationDecision()
    {
        var apiAssembly = typeof(Reeve.Api.Controllers.HelpersController).Assembly;

        var controllerTypes = apiAssembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t.IsSubclassOf(typeof(ControllerBase)))
            .OrderBy(t => t.Name)
            .ToList();

        controllerTypes.Should().NotBeEmpty("the assembly must contain at least one controller");

        var violations = new List<string>();

        foreach (var controllerType in controllerTypes)
        {
            var classHasAllowAnonymous = controllerType.GetCustomAttribute<AllowAnonymousAttribute>() is not null;
            var classHasAuthorize = controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any();

            var actionMethods = controllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<HttpGetAttribute>(inherit: true) is not null ||
                            m.GetCustomAttribute<HttpPostAttribute>(inherit: true) is not null ||
                            m.GetCustomAttribute<HttpPutAttribute>(inherit: true) is not null ||
                            m.GetCustomAttribute<HttpDeleteAttribute>(inherit: true) is not null ||
                            m.GetCustomAttribute<HttpPatchAttribute>(inherit: true) is not null)
                .ToList();

            foreach (var method in actionMethods)
            {
                var key = $"{controllerType.Name}.{method.Name}";

                if (ExplicitlyPublicActions.Contains(key))
                    continue;

                var methodHasAllowAnonymous = method.GetCustomAttribute<AllowAnonymousAttribute>() is not null;
                var methodHasAuthorize = method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any();

                var hasDecision = classHasAuthorize || methodHasAuthorize
                                  || classHasAllowAnonymous || methodHasAllowAnonymous;

                if (!hasDecision)
                {
                    violations.Add($"  • {key} — no [Authorize] or [AllowAnonymous] (add to ExplicitlyPublicActions if intentionally public)");
                }
            }
        }

        violations.Should().BeEmpty(
            $"every controller action must have an authorization decision.\n" +
            $"Violations ({violations.Count}):\n{string.Join('\n', violations)}\n" +
            $"add [Authorize(Policy = ...)] to the action/controller, or add it to ExplicitlyPublicActions if it is intentionally public.");
    }

    [Fact]
    public void ExplicitlyPublicActions_AllExistInAssembly()
    {
        var apiAssembly = typeof(Reeve.Api.Controllers.HelpersController).Assembly;

        var knownActions = apiAssembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t.IsSubclassOf(typeof(ControllerBase)))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(m => $"{t.Name}.{m.Name}"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var staleEntries = ExplicitlyPublicActions
            .Where(e => !knownActions.Contains(e))
            .ToList();

        staleEntries.Should().BeEmpty(
            $"ExplicitlyPublicActions contains entries that do not match any controller action. " +
            $"Stale entries: {string.Join(", ", staleEntries)}. " +
            $"Remove them or fix the spelling.");
    }
}

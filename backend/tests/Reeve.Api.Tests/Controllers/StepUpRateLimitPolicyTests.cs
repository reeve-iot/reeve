using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Api.Controllers;

namespace Reeve.Api.Tests.Controllers;

public sealed class StepUpRateLimitPolicyTests
{
    private static readonly Type[] StepUpControllers = [typeof(StepUpController), typeof(StepUpProviderController)];

    private static IReadOnlyList<MethodInfo> StepUpRoutes() =>
        [.. StepUpControllers
            .SelectMany(controller => controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes().OfType<HttpMethodAttribute>().Any())];

    private static readonly Dictionary<string, string> ExpectedPolicyByRoute = new(StringComparer.Ordinal)
    {
        [$"{nameof(StepUpController)}.{nameof(StepUpController.Begin)}"] = "2fa-step-up",
        [$"{nameof(StepUpController)}.{nameof(StepUpController.Verify)}"] = "2fa-step-up",
        [$"{nameof(StepUpController)}.{nameof(StepUpController.VerifyPassword)}"] = "step-up-password",
        [$"{nameof(StepUpController)}.{nameof(StepUpController.BeginAssertion)}"] = "2fa-step-up",
        [$"{nameof(StepUpController)}.{nameof(StepUpController.VerifyAssertion)}"] = "2fa-step-up",

        [$"{nameof(StepUpProviderController)}.{nameof(StepUpProviderController.Begin)}"] = "2fa-step-up",
        [$"{nameof(StepUpProviderController)}.{nameof(StepUpProviderController.Callback)}"] = "2fa-step-up",
    };

    private static string RouteKey(MethodInfo route) => $"{route.DeclaringType!.Name}.{route.Name}";

    [Fact]
    public void Every_step_up_route_is_rate_limited_under_its_own_policy()
    {
        var routes = StepUpRoutes();

        routes.Should().HaveCountGreaterThanOrEqualTo(7,
            "begin, verify, verify-password, both WebAuthn assertion routes and the provider " +
            "ceremony's two are the seven this file covers");

        foreach (var route in routes)
        {
            var limiter = route.GetCustomAttribute<EnableRateLimitingAttribute>();

            limiter.Should().NotBeNull(
                "{0} is reachable over HTTP with no rate limiter at all", RouteKey(route));

            ExpectedPolicyByRoute.TryGetValue(RouteKey(route), out var expected).Should().BeTrue(
                "{0} is a step-up route whose budget nobody has declared — say which one it takes", RouteKey(route));

            limiter!.PolicyName.Should().Be(expected,
                "{0} must draw on the budget its threat model calls for, not merely on some step-up budget", RouteKey(route));
        }
    }

    [Fact]
    public void The_password_answer_takes_a_password_doors_budget()
    {
        var route = typeof(StepUpController)
            .GetMethod(nameof(StepUpController.VerifyPassword), BindingFlags.Public | BindingFlags.Instance);

        route.Should().NotBeNull("the password answer must be reachable at all");
        route!.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName
            .Should().Be("step-up-password");
    }

    [Fact]
    public void No_step_up_route_draws_on_the_enrolment_budget()
    {
        StepUpRoutes()
            .Select(m => m.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName ?? "<no limiter>")
            .Should().NotContain("2fa-enroll-verify",
                "sharing that bucket is what let a regeneration attempt be refused for an hour");
    }
}

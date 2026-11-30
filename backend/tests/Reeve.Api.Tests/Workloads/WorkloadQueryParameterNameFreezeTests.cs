using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Controllers;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadQueryParameterNameFreezeTests
{
    private static IReadOnlyList<(Type Controller, MethodInfo Action, ParameterInfo Parameter)> QueryParameters()
    {
        var controllers = typeof(WorkloadsController).Assembly.GetTypes()
            .Select(t => (Type: t, Route: t.GetCustomAttribute<RouteAttribute>()?.Template))
            .Where(x => x.Route is not null
                && x.Route.Contains("workload", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Type)
            .ToList();

        controllers.Should().HaveCountGreaterThanOrEqualTo(13,
            "reflection must still find the workload controllers; a gate that discovers nothing passes vacuously");

        return controllers
            .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetParameters()
                    .Where(p => p.GetCustomAttribute<FromQueryAttribute>() is not null)
                    .Select(p => (Controller: c, Action: m, Parameter: p))))
            .ToList();
    }

    [Fact]
    public void Every_workload_query_parameter_declares_its_key()
    {
        var parameters = QueryParameters();
        parameters.Should().HaveCountGreaterThanOrEqualTo(13,
            "the gate is only as wide as what it discovered");

        var unpinned = parameters
            .Where(x => string.IsNullOrEmpty(x.Parameter.GetCustomAttribute<FromQueryAttribute>()!.Name))
            .Select(x => $"{x.Controller.Name}.{x.Action.Name}({x.Parameter.Name})")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        unpinned.Should().BeEmpty(
            "these keys are derived from the parameter name and would move with it: "
            + string.Join(", ", unpinned));
    }

    [Fact]
    public void The_identifiers_the_rename_touches_keep_the_keys_the_clients_already_send()
    {
        var keys = QueryParameters()
            .Select(x => x.Parameter.GetCustomAttribute<FromQueryAttribute>()!.Name)
            .Where(n => n is "pluginTypeId" or "pluginInstanceId")
            .ToList();

        keys.Should().HaveCount(5, "one retained-volume filter and four plugin-instance filters bind by these keys");
        keys.Should().Contain("pluginTypeId");
        keys.Should().Contain("pluginInstanceId");
    }
}

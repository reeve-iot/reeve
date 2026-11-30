using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Plugins.Routes;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Routes;

public sealed class PluginInstanceRoutesTests
{
    private readonly Guid _instanceId = Guid.NewGuid();

    [Fact]
    public async Task A_published_route_answers_under_the_instance_prefix()
    {
        await using var host = await PluginRouteHost.StartAsync();

        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("hello", "v1");
            routes.Answer("hello", ["POST"], _ => "posted");
        }).Refusal.Should().BeNull();

        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "hello"))).Should().Be("v1");
        var posted = await host.Client.PostAsync(PluginRouteHost.Path(_instanceId, "hello"), null);
        (await posted.Content.ReadAsStringAsync()).Should().Be("posted");
    }

    [Fact]
    public async Task A_republished_route_dispatches_to_the_new_code()
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes => routes.Get("hello", "v1"));
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "hello"))).Should().Be("v1");

        host.CaptureAndPublish(_instanceId, routes => routes.Get("hello", "v2"));

        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "hello"))).Should().Be("v2");
    }

    [Fact]
    public async Task A_republished_route_carries_its_new_access_rules()
    {
        await using var host = await PluginRouteHost.StartAsync();
        var path = PluginRouteHost.Path(_instanceId, "hello");
        host.CaptureAndPublish(_instanceId, routes => routes.Get("hello", "v", new PluginRouteOptions { AllowAnonymous = true }));
        (await host.Client.SendAsync(PluginRouteHost.Request(HttpMethod.Get, path, PluginRouteHost.Anonymous))).StatusCode
            .Should().Be(HttpStatusCode.OK);

        host.CaptureAndPublish(_instanceId, routes =>
            routes.Get("hello", "v", new PluginRouteOptions { RequiredPermission = PluginRouteHost.GrantedPermission }));

        (await host.Client.SendAsync(PluginRouteHost.Request(HttpMethod.Get, path, PluginRouteHost.Anonymous))).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
        (await host.Client.SendAsync(PluginRouteHost.Request(HttpMethod.Get, path))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await host.Client.SendAsync(PluginRouteHost.Request(HttpMethod.Get, path, permissions: PluginRouteHost.GrantedPermission)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_route_the_new_set_no_longer_maps_answers_not_found()
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("kept", "kept");
            routes.Get("dropped/{id}", context => context.Route("id"));
            routes.Answer("kept", ["POST"], _ => "posted");
        });
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "dropped/7"))).Should().Be("7");

        host.CaptureAndPublish(_instanceId, routes => routes.Get("kept", "kept again"));

        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "dropped/7"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.PostAsync(PluginRouteHost.Path(_instanceId, "kept"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "kept"))).Should().Be("kept again");
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "never-mapped"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.GetStringAsync("/elsewhere")).Should().Be("spa",
            "a path outside the plugin prefix falls through, so the 404s above come from the instance's prefix");
    }

    public enum RouteChange
    {
        MethodSetGrew,
        MethodSetNarrowed,
        ParameterMadeOptional,
        ParameterWidenedToCatchAll,
    }

    [Theory]
    [InlineData(RouteChange.MethodSetGrew)]
    [InlineData(RouteChange.MethodSetNarrowed)]
    [InlineData(RouteChange.ParameterMadeOptional)]
    [InlineData(RouteChange.ParameterWidenedToCatchAll)]
    public async Task A_route_the_new_set_maps_differently_over_the_same_paths_serves_the_new_code(RouteChange change)
    {
        await using var host = await PluginRouteHost.StartAsync();
        var (before, after, path) = change switch
        {
            RouteChange.MethodSetGrew => (Map(routes => routes.Get("x", "v1")),
                Map(routes => routes.Answer("x", ["GET", "POST"], _ => "v2")), "x"),
            RouteChange.MethodSetNarrowed => (Map(routes => routes.Answer("x", ["GET", "POST"], _ => "v1")),
                Map(routes => routes.Get("x", "v2")), "x"),
            RouteChange.ParameterMadeOptional => (Map(routes => routes.Get("things/{id}", "v1")),
                Map(routes => routes.Get("things/{id?}", "v2")), "things/5"),
            _ => (Map(routes => routes.Get("files/{name}", "v1")),
                Map(routes => routes.Get("files/{*path}", "v2")), "files/a"),
        };
        host.CaptureAndPublish(_instanceId, before);
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, path))).Should().Be("v1");

        host.CaptureAndPublish(_instanceId, after);

        var response = await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, path));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("v2");
    }

    [Fact]
    public async Task A_suspended_instance_answers_unavailable_until_it_publishes_again()
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("old", "old");
            routes.Get("live", "live");
        });
        host.CaptureAndPublish(_instanceId, routes => routes.Get("live", "live"));

        host.Routes.Suspend(_instanceId);

        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "live"))).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "old"))).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        host.CaptureAndPublish(_instanceId, routes => routes.Get("live", "back"));

        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "live"))).Should().Be("back");
    }

    [Fact]
    public async Task An_instance_that_never_published_answers_not_found_when_suspended()
    {
        await using var host = await PluginRouteHost.StartAsync();

        host.Routes.Suspend(_instanceId);

        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "live"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_forgotten_instance_answers_not_found_on_every_route_it_mapped()
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes => routes.Get("live", "live"));
        host.Routes.Suspend(_instanceId);

        host.Routes.Forget(_instanceId);

        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "live"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    public enum Replacement
    {
        Stopped,
        Deleted,
        Republished,
    }

    [Theory]
    [InlineData(Replacement.Stopped, HttpStatusCode.ServiceUnavailable)]
    [InlineData(Replacement.Deleted, HttpStatusCode.NotFound)]
    [InlineData(Replacement.Republished, HttpStatusCode.ServiceUnavailable)]
    public async Task A_request_routed_before_its_set_was_replaced_answers_for_the_replacement_and_keeps_none_of_the_replaced_code(
        Replacement replacement, HttpStatusCode expected)
    {
        await using var host = await PluginRouteHost.StartAsync();
        var replacedCode = PublishRouteOwning(host, "r");
        var request = PluginRouteHost.Request(HttpMethod.Get, PluginRouteHost.Path(_instanceId, "r"));
        request.Headers.Add(PluginRouteHost.HoldHeader, "routed, not yet authorized");
        var inFlight = host.Client.SendAsync(request);
        await host.Held.Parked;

        switch (replacement)
        {
            case Replacement.Stopped:
                host.Routes.Suspend(_instanceId);
                break;
            case Replacement.Deleted:
                host.Routes.Suspend(_instanceId);
                host.Routes.Forget(_instanceId);
                break;
            default:
                host.CaptureAndPublish(_instanceId, routes => routes.Get("r", "republished"));
                break;
        }
        host.Held.Release();

        var answer = await inFlight;
        CollectUntilDead(replacedCode).Should().BeTrue(
            "the endpoint the request was routed to, which the host's authorization cache now keeps, holds none of the replaced code");
        answer.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Suspending_one_instance_leaves_another_instances_routes_serving()
    {
        await using var host = await PluginRouteHost.StartAsync();
        var other = Guid.NewGuid();
        host.CaptureAndPublish(_instanceId, routes => routes.Get("r", "mine"));
        host.CaptureAndPublish(other, routes => routes.Get("r", "other"));

        host.Routes.Suspend(_instanceId);

        (await host.Client.GetStringAsync(PluginRouteHost.Path(other, "r"))).Should().Be("other");
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "r"))).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    public enum Violation
    {
        RootedPattern,
        AppRootedPattern,
        AnotherInstancesPrefixRooted,
        DotSegment,
        UnparsablePattern,
        NoPattern,
        UnresolvableConstraint,
        ConstraintWithUnreadableArgument,
        MapRoutesThrows,
        NoHandler,
        NoMethod,
        MethodNotAToken,
        PermissionOutsideTheCatalogue,
        PolicyThatIsNotAPermission,
        PermissionWithoutAPolicy,
        AnonymousWithAPermission,
    }

    [Theory]
    [InlineData(Violation.RootedPattern)]
    [InlineData(Violation.AppRootedPattern)]
    [InlineData(Violation.AnotherInstancesPrefixRooted)]
    [InlineData(Violation.DotSegment)]
    [InlineData(Violation.UnparsablePattern)]
    [InlineData(Violation.NoPattern)]
    [InlineData(Violation.UnresolvableConstraint)]
    [InlineData(Violation.ConstraintWithUnreadableArgument)]
    [InlineData(Violation.MapRoutesThrows)]
    [InlineData(Violation.NoHandler)]
    [InlineData(Violation.NoMethod)]
    [InlineData(Violation.MethodNotAToken)]
    [InlineData(Violation.PermissionOutsideTheCatalogue)]
    [InlineData(Violation.PolicyThatIsNotAPermission)]
    [InlineData(Violation.PermissionWithoutAPolicy)]
    [InlineData(Violation.AnonymousWithAPermission)]
    public async Task A_set_with_a_route_the_host_will_not_build_is_refused_whole_and_routing_keeps_following_changes(Violation violation)
    {
        await using var host = await PluginRouteHost.StartAsync();
        var other = Guid.NewGuid();

        var set = host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("ok", "plugin");
            Commit(violation, routes, other);
        });

        set.Refusal.Should().NotBeNullOrWhiteSpace();
        (await host.Client.GetStringAsync(PluginRouteHost.HostRoute)).Should().Be("host");
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "ok"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.GetAsync(PluginRouteHost.Path(other, "x"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        host.CaptureAndPublish(other, routes => routes.Get("x", "other"));
        (await host.Client.GetStringAsync(PluginRouteHost.Path(other, "x"))).Should().Be("other");
    }

    [Fact]
    public async Task A_set_refused_after_routing_started_leaves_it_following_changes()
    {
        await using var host = await PluginRouteHost.StartAsync();
        var other = Guid.NewGuid();
        (await host.Client.GetStringAsync(PluginRouteHost.HostRoute)).Should().Be("host");

        host.CaptureAndPublish(_instanceId, routes => Commit(Violation.UnresolvableConstraint, routes, other))
            .Refusal.Should().NotBeNull();
        host.CaptureAndPublish(other, routes => routes.Get("x", "other"));

        (await host.Client.GetStringAsync(PluginRouteHost.Path(other, "x"))).Should().Be("other");
        (await host.Client.GetStringAsync(PluginRouteHost.HostRoute)).Should().Be("host");
    }

    [Fact]
    public async Task A_pattern_that_spells_another_prefix_stays_under_its_own_instance()
    {
        await using var host = await PluginRouteHost.StartAsync();
        var other = Guid.NewGuid();
        host.CaptureAndPublish(other, routes => routes.Get("x", "other"));

        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get($"api/plugin/{other:D}/x", "mine");
            routes.Get("api/devices", "mine");
        }).Refusal.Should().BeNull();

        (await host.Client.GetStringAsync(PluginRouteHost.Path(other, "x"))).Should().Be("other");
        (await host.Client.GetStringAsync(PluginRouteHost.HostRoute)).Should().Be("host");
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, $"api/plugin/{other:D}/x"))).Should().Be("mine");
    }

    [Fact]
    public async Task A_set_using_the_routing_a_plugin_may_use_is_published()
    {
        await using var host = await PluginRouteHost.StartAsync();

        var set = host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("", "root");
            routes.Get("ok/{id:int}", context => $"plugin {context.Route("id")}");
            routes.Get("files/{name}.{ext}", context => $"{context.Route("name")} as {context.Route("ext")}");
            routes.Get("tree/{**path}", context => context.Route("path"));
            routes.Map("body", ["POST"], async context =>
            {
                var marker = await context.Request.ReadFromJsonAsync<RouteMarker>();
                await context.Response.WriteAsync(marker!.Value);
            });
            routes.Answer("methods", ["PUT", "DELETE"], _ => "methods");
        });

        set.Refusal.Should().BeNull();
        (await host.Client.GetStringAsync($"/api/plugin/{_instanceId:D}")).Should().Be("root");
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "ok/4"))).Should().Be("plugin 4");
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "ok/four"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "files/a.txt"))).Should().Be("a as txt");
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "tree/a/b"))).Should().Be("a/b");
        var posted = await host.Client.PostAsJsonAsync(PluginRouteHost.Path(_instanceId, "body"), new RouteMarker("sent"));
        (await posted.Content.ReadAsStringAsync()).Should().Be("sent");
        (await host.Client.DeleteAsync(PluginRouteHost.Path(_instanceId, "methods"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.Client.GetStringAsync(PluginRouteHost.HostRoute)).Should().Be("host");
    }

    public enum Caller
    {
        Anonymous,
        SignedInWithoutThePermission,
        SignedInWithThePermission,
        SignedInWithAWorkloadTokenThatCarriesThePermission,
    }

    [Theory]
    [InlineData(Caller.Anonymous, HttpStatusCode.Unauthorized)]
    [InlineData(Caller.SignedInWithoutThePermission, HttpStatusCode.Forbidden)]
    [InlineData(Caller.SignedInWithThePermission, HttpStatusCode.OK)]
    [InlineData(Caller.SignedInWithAWorkloadTokenThatCarriesThePermission, HttpStatusCode.Forbidden)]
    public async Task A_route_requiring_a_permission_answers_each_caller_as_a_host_route_requiring_it_does(
        Caller caller, HttpStatusCode expected)
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes =>
            routes.Get("control", "plugin controlled", new PluginRouteOptions { RequiredPermission = PluginRouteHost.GrantedPermission }))
            .Refusal.Should().BeNull();

        var plugin = await host.Client.SendAsync(As(caller, PluginRouteHost.Path(_instanceId, "control")));
        var hostRoute = await host.Client.SendAsync(As(caller, PluginRouteHost.HostPermissionRoute));

        plugin.StatusCode.Should().Be(expected);
        hostRoute.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData(false, Caller.Anonymous, HttpStatusCode.Unauthorized)]
    [InlineData(false, Caller.SignedInWithoutThePermission, HttpStatusCode.OK)]
    [InlineData(false, Caller.SignedInWithAWorkloadTokenThatCarriesThePermission, HttpStatusCode.Forbidden)]
    [InlineData(true, Caller.Anonymous, HttpStatusCode.OK)]
    public async Task A_route_without_a_permission_requires_a_signed_in_caller_unless_it_allows_anonymous_ones(
        bool allowAnonymous, Caller caller, HttpStatusCode expected)
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes =>
            routes.Get("open", "open", allowAnonymous ? new PluginRouteOptions { AllowAnonymous = true } : null));

        (await host.Client.SendAsync(As(caller, PluginRouteHost.Path(_instanceId, "open")))).StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Every_host_convention_applies_to_every_plugin_route()
    {
        await using var host = await PluginRouteHost.StartAsync([new MarkingConvention()]);

        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("a", "a");
            routes.Answer("b", ["POST"], _ => "b");
        });

        foreach (var response in new[]
                 {
                     await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "a")),
                     await host.Client.PostAsync(PluginRouteHost.Path(_instanceId, "b"), null),
                 })
        {
            response.Headers.GetValues("X-Route-Marker").Should().Equal("host");
            response.Headers.GetValues("X-Filtered").Should().Equal("around the handler");
        }
    }

    [Fact]
    public async Task A_host_filter_that_answers_itself_is_the_answer_and_the_handler_does_not_run()
    {
        var convention = new ObservingConvention();
        await using var host = await PluginRouteHost.StartAsync([convention]);
        var ran = 0;
        host.CaptureAndPublish(_instanceId, routes => routes.Get("r", _ =>
        {
            Interlocked.Increment(ref ran);
            return "plugin";
        }));
        var request = PluginRouteHost.Request(HttpMethod.Get, PluginRouteHost.Path(_instanceId, "r"));
        request.Headers.Add(ObservingConvention.AnswerHeader, "host");

        (await host.Client.SendAsync(request)).StatusCode.Should().Be((HttpStatusCode)ObservingConvention.HostAnswer);

        ran.Should().Be(0);
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "r"))).Should().Be("plugin");
    }

    [Fact]
    public async Task A_host_filter_keeps_its_request_scope_and_items_while_the_handler_sees_neither()
    {
        var convention = new ObservingConvention();
        await using var host = await PluginRouteHost.StartAsync([convention]);
        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("returns", context =>
                context.Items.ContainsKey(ObservingConvention.RequestServicesKey) ? "host items"
                : context.RequestServices.GetService(typeof(IServiceScopeFactory)) is not null ? "host services"
                : "own");
            routes.Map("throws", ["GET"], _ => throw new InvalidOperationException("the handler failed"));
        });

        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "returns"))).Should().Be("own");
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "throws"))).StatusCode.Should().Be(HttpStatusCode.InternalServerError);

        convention.RestoredAfterTheHandler.Should().Equal(true, true);
        convention.HostResolves.Should().Equal(true, true);
    }

    public enum Callback
    {
        OnCompletedAfterABody,
        OnStartingWithoutABody,
        ContinuationAfterTheHandlerReturned,
    }

    [Theory]
    [InlineData(Callback.OnCompletedAfterABody)]
    [InlineData(Callback.OnStartingWithoutABody)]
    [InlineData(Callback.ContinuationAfterTheHandlerReturned)]
    public async Task Code_the_handler_leaves_behind_resolves_no_host_service_after_the_handler_returned(Callback callback)
    {
        var convention = new ObservingConvention();
        await using var host = await PluginRouteHost.StartAsync([convention]);
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.CaptureAndPublish(_instanceId, routes => routes.Map("later", ["GET"], async context =>
        {
            Task Probe()
            {
                seen.TrySetResult(LeftBehindProbe(context));
                return Task.CompletedTask;
            }

            switch (callback)
            {
                case Callback.OnCompletedAfterABody:
                    context.Response.OnCompleted(Probe);
                    await context.Response.WriteAsync("ok");
                    break;
                case Callback.OnStartingWithoutABody:
                    context.Response.OnStarting(Probe);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    break;
                default:
                    _ = returned.Task.ContinueWith(_ => Probe(), TaskScheduler.Default);
                    break;
            }
        }));

        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "later"))).IsSuccessStatusCode.Should().BeTrue();
        returned.SetResult();

        (await seen.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be("missing refused missing refused");
        convention.HostResolves.Should().Equal(true);
    }

    [Fact]
    public async Task A_handler_cannot_replace_its_request_services()
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes => routes.Get("replace", context =>
        {
            try
            {
                context.RequestServices = new ServiceCollection().BuildServiceProvider();
                return "replaced";
            }
            catch (InvalidOperationException)
            {
                return "refused";
            }
        }));

        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "replace"))).Should().Be("refused");
    }

    private static string LeftBehindProbe(HttpContext context)
    {
        var hostOwned = typeof(ILogger<RouteMarker>);
        var throughFeature = context.Features.Get<IServiceProvidersFeature>()!.RequestServices;
        return string.Join(' ',
            Resolve(context.RequestServices, hostOwned, Resolution.Direct),
            Resolve(context.RequestServices, hostOwned, Resolution.ThroughANewScope),
            Resolve(throughFeature, hostOwned, Resolution.Direct),
            Resolve(throughFeature, hostOwned, Resolution.ThroughItsOwnProvider));
    }

    [Fact]
    public async Task Request_metrics_name_a_plugin_route_by_its_template_without_the_instance_id()
    {
        await using var host = await PluginRouteHost.StartAsync();
        var other = Guid.NewGuid();
        host.CaptureAndPublish(_instanceId, routes => routes.Get("things/{id}", "mine"));
        host.CaptureAndPublish(other, routes => routes.Get("things/{id}", "other"));
        host.Routes.Suspend(other);
        using var recorded = new RecordedRoutes(host.Services.GetRequiredService<IMeterFactory>());

        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "things/1"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "unmapped"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.GetAsync(PluginRouteHost.Path(other, "things/2"))).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await host.Client.GetAsync(PluginRouteHost.Path(Guid.NewGuid(), "x"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await recorded.TakeAsync(4)).Should().BeEquivalentTo(
            "api/plugin/{instanceId}/things/{id}",
            "api/plugin/{instanceId}/{**rest}",
            "api/plugin/{instanceId}/{**rest}",
            "api/plugin/{**rest}");
    }

    [Fact]
    public async Task A_route_mapped_after_map_routes_returned_is_refused_and_changes_nothing()
    {
        await using var host = await PluginRouteHost.StartAsync();
        IPluginRouteBuilder? kept = null;
        host.CaptureAndPublish(_instanceId, routes =>
        {
            kept = routes;
            routes.Get("a", "a");
        });

        var late = () => kept!.Get("late", "late");

        late.Should().Throw<InvalidOperationException>();
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "late"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "a"))).Should().Be("a");
    }

    public enum Resolution
    {
        Direct,
        Required,
        Enumerable,
        ThroughItsOwnProvider,
        ThroughANewScope,
        Keyed,
    }

    [Theory]
    [InlineData(Resolution.Direct)]
    [InlineData(Resolution.Required)]
    [InlineData(Resolution.Enumerable)]
    [InlineData(Resolution.ThroughItsOwnProvider)]
    [InlineData(Resolution.ThroughANewScope)]
    [InlineData(Resolution.Keyed)]
    public async Task A_handler_resolves_no_host_service_that_the_hosts_request_scope_resolves(Resolution resolution)
    {
        var convention = new ObservingConvention();
        await using var host = await PluginRouteHost.StartAsync([convention]);
        host.CaptureAndPublish(_instanceId, routes => routes.Get("services", context =>
            Resolve(context.RequestServices, typeof(ILogger<RouteMarker>), resolution)));

        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "services"))).Should().BeOneOf("missing", "refused");
        convention.HostResolves.Should().Equal(true);
    }

    [Fact]
    public async Task The_aspnet_helpers_a_handler_calls_work_without_host_services()
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Map("echo", ["POST"], async context =>
            {
                var marker = await context.Request.ReadFromJsonAsync<RouteMarker>();
                await context.Response.WriteAsJsonAsync(marker! with { Value = marker.Value + "!" });
            });
            routes.Map("ok", ["GET"], context => Results.Ok(new RouteMarker("ok")).ExecuteAsync(context));
            routes.Map("text", ["GET"], context => Results.Text("plain").ExecuteAsync(context));
            routes.Map("status", ["GET"], context => Results.StatusCode(StatusCodes.Status202Accepted).ExecuteAsync(context));
            routes.Map("problem", ["GET"], context => Results.Problem("broken", statusCode: StatusCodes.Status409Conflict).ExecuteAsync(context));
            routes.Map("forbid", ["GET"], context => Results.Forbid().ExecuteAsync(context));
        });

        var echoed = await host.Client.PostAsJsonAsync(PluginRouteHost.Path(_instanceId, "echo"), new RouteMarker("hi"));
        (await echoed.Content.ReadFromJsonAsync<RouteMarker>()).Should().Be(new RouteMarker("hi!"));
        (await host.Client.GetFromJsonAsync<RouteMarker>(PluginRouteHost.Path(_instanceId, "ok"))).Should().Be(new RouteMarker("ok"));
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "text"))).Should().Be("plain");
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "status"))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var problem = await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "problem"));
        problem.StatusCode.Should().Be(HttpStatusCode.Conflict);
        problem.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await problem.Content.ReadAsStringAsync()).Should().Contain("broken");
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "forbid"))).StatusCode
            .Should().Be(HttpStatusCode.InternalServerError, "an authentication result needs a host service");
    }

    [Fact]
    public async Task A_refused_set_replaces_the_previous_one_so_its_routes_answer_not_found()
    {
        await using var host = await PluginRouteHost.StartAsync();
        host.CaptureAndPublish(_instanceId, routes => routes.Get("ok", "plugin"));

        host.CaptureAndPublish(_instanceId, routes =>
        {
            routes.Get("ok", "plugin");
            Commit(Violation.MapRoutesThrows, routes, Guid.NewGuid());
        });

        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "ok"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_plugin_without_routes_publishes_nothing()
    {
        await using var host = await PluginRouteHost.StartAsync();

        var set = host.Routes.Capture(_instanceId, new object());
        host.Routes.Publish(_instanceId, set);

        set.Endpoints.Should().BeEmpty();
        set.Refusal.Should().BeNull();
        (await host.Client.GetAsync(PluginRouteHost.Path(_instanceId, "x"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Every_change_signals_the_change_token_it_handed_out()
    {
        await using var host = await PluginRouteHost.StartAsync();

        foreach (var change in new Action[]
                 {
                     () => host.CaptureAndPublish(_instanceId, routes => routes.Get("r", "r")),
                     () => host.Routes.Suspend(_instanceId),
                     () => host.Routes.Forget(_instanceId),
                 })
        {
            var token = host.Routes.GetChangeToken();
            var fired = false;
            using var registration = token.RegisterChangeCallback(_ => fired = true, null);
            change();
            token.HasChanged.Should().BeTrue();
            fired.Should().BeTrue();
        }

        host.Routes.GetChangeToken().HasChanged.Should().BeFalse("the token handed out after the last change is a fresh one");
    }

    [Fact]
    public async Task A_change_made_while_signals_are_deferred_signals_when_the_deferral_ends()
    {
        await using var host = await PluginRouteHost.StartAsync();
        var token = host.Routes.GetChangeToken();

        using (PluginInstanceRoutes.DeferSignals())
        {
            host.CaptureAndPublish(_instanceId, routes => routes.Get("r", "r"));
            token.HasChanged.Should().BeFalse();
        }

        token.HasChanged.Should().BeTrue();
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "r"))).Should().Be("r");
    }

    [Fact]
    public async Task Concurrent_publishes_and_suspends_of_different_instances_settle_on_each_instances_last_set()
    {
        await using var host = await PluginRouteHost.StartAsync();
        var instances = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid()).ToArray();
        using var start = new ManualResetEventSlim();

        var workers = instances.Select((id, index) => Task.Run(() =>
        {
            start.Wait();
            for (var round = 0; round < 40; round++)
            {
                var label = $"{index}-{round}";
                host.CaptureAndPublish(id, routes => routes.Get("r", label));
                host.Routes.Suspend(id);
            }
            var final = $"final-{index}";
            host.CaptureAndPublish(id, routes => routes.Get("r", final));
        })).ToArray();
        start.Set();
        await Task.WhenAll(workers);

        for (var index = 0; index < instances.Length; index++)
            (await host.Client.GetStringAsync(PluginRouteHost.Path(instances[index], "r"))).Should().Be($"final-{index}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference PublishRouteOwning(PluginRouteHost host, string pattern)
    {
        var owner = new RouteMarker("owned by the replaced code");
        host.CaptureAndPublish(_instanceId, routes => routes.Get(pattern, _ => owner.Value));
        return new WeakReference(owner);
    }

    private static bool CollectUntilDead(WeakReference reference)
    {
        for (var attempt = 0; attempt < 10 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !reference.IsAlive;
    }

    private static string Resolve(IServiceProvider services, Type logger, Resolution resolution)
    {
        try
        {
            object? resolved = resolution switch
            {
                Resolution.Direct => services.GetService(logger),
                Resolution.Required => services.GetRequiredService(logger),
                Resolution.Enumerable => ((IEnumerable<object>)services.GetRequiredService(typeof(IEnumerable<>).MakeGenericType(logger))).Single(),
                Resolution.ThroughItsOwnProvider => services.GetRequiredService<IServiceProvider>().GetService(logger),
                Resolution.ThroughANewScope => services.CreateScope().ServiceProvider.GetService(logger),
                _ => services.GetKeyedService(logger, null),
            };
            return resolved is null ? "missing" : "resolved";
        }
        catch (InvalidOperationException)
        {
            return "refused";
        }
    }

    private static HttpRequestMessage As(Caller caller, string path) => caller switch
    {
        Caller.Anonymous => PluginRouteHost.Request(HttpMethod.Get, path, PluginRouteHost.Anonymous),
        Caller.SignedInWithoutThePermission => PluginRouteHost.Request(HttpMethod.Get, path),
        Caller.SignedInWithAWorkloadTokenThatCarriesThePermission =>
            PluginRouteHost.Request(HttpMethod.Get, path, PluginRouteHost.WorkloadToken, PluginRouteHost.GrantedPermission),
        _ => PluginRouteHost.Request(HttpMethod.Get, path, permissions: PluginRouteHost.GrantedPermission),
    };

    private static void Commit(Violation violation, IPluginRouteBuilder routes, Guid other)
    {
        switch (violation)
        {
            case Violation.RootedPattern:
                routes.Get(PluginRouteHost.HostRoute, "escaped");
                break;
            case Violation.AppRootedPattern:
                routes.Get("~" + PluginRouteHost.HostRoute, "escaped");
                break;
            case Violation.AnotherInstancesPrefixRooted:
                routes.Get($"/api/plugin/{other:D}/x", "escaped");
                break;
            case Violation.DotSegment:
                routes.Get("../x", "escaped");
                break;
            case Violation.UnparsablePattern:
                routes.Get("items/{id", "broken");
                break;
            case Violation.NoPattern:
                routes.Get(null!, "nothing");
                break;
            case Violation.UnresolvableConstraint:
                routes.Get("items/{id:nosuchconstraint}", "broken");
                break;
            case Violation.ConstraintWithUnreadableArgument:
                routes.Get("items/{id:min(many)}", "broken");
                break;
            case Violation.MapRoutesThrows:
                throw new InvalidOperationException("the plugin failed while mapping");
            case Violation.NoHandler:
                routes.Map("silent", ["GET"], null!);
                break;
            case Violation.NoMethod:
                routes.Answer("nothing", [], _ => "nothing");
                break;
            case Violation.MethodNotAToken:
                routes.Answer("odd", ["GE T"], _ => "odd");
                break;
            case Violation.PermissionOutsideTheCatalogue:
                routes.Get("guarded", "guarded", new PluginRouteOptions { RequiredPermission = "plugins.own" });
                break;
            case Violation.PolicyThatIsNotAPermission:
                routes.Get("guarded", "guarded", new PluginRouteOptions { RequiredPermission = AuthorizationPolicies.AccessToken });
                break;
            case Violation.PermissionWithoutAPolicy:
                routes.Get("guarded", "guarded", new PluginRouteOptions { RequiredPermission = PermissionCodes.RoomsView });
                break;
            case Violation.AnonymousWithAPermission:
                routes.Get("guarded", "guarded",
                    new PluginRouteOptions { AllowAnonymous = true, RequiredPermission = PluginRouteHost.GrantedPermission });
                break;
        }
    }

    private static Action<IPluginRouteBuilder> Map(Action<IPluginRouteBuilder> map) => map;

    private sealed class ObservingConvention : IPluginRouteConvention
    {
        public const string AnswerHeader = "X-Test-Host-Answers";
        public const int HostAnswer = StatusCodes.Status418ImATeapot;
        public static readonly object RequestServicesKey = new();

        public ConcurrentQueue<bool> RestoredAfterTheHandler { get; } = new();

        public ConcurrentQueue<bool> HostResolves { get; } = new();

        public void Apply(IEndpointConventionBuilder pluginEndpoint) =>
            pluginEndpoint.AddEndpointFilter(async (invocation, next) =>
            {
                var http = invocation.HttpContext;
                if (http.Request.Headers.ContainsKey(AnswerHeader))
                    return Results.StatusCode(HostAnswer);
                var requestServices = http.RequestServices;
                http.Items[RequestServicesKey] = requestServices;
                HostResolves.Enqueue(requestServices.GetService(typeof(ILogger<RouteMarker>)) is not null);
                try
                {
                    return await next(invocation);
                }
                finally
                {
                    RestoredAfterTheHandler.Enqueue(ReferenceEquals(requestServices, http.RequestServices));
                }
            });
    }

    private sealed class RecordedRoutes : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<string?> _routes = new();
        private readonly SemaphoreSlim _recorded = new(0);

        public RecordedRoutes(IMeterFactory meters)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Name == "http.server.request.duration")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                string? route = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "http.route")
                        route = tag.Value as string;
                }
                _routes.Enqueue(route);
                _recorded.Release();
            });
            _listener.Start();
        }

        public async Task<IReadOnlyList<string?>> TakeAsync(int count)
        {
            for (var index = 0; index < count; index++)
                (await _recorded.WaitAsync(TimeSpan.FromMinutes(1))).Should().BeTrue("every request records its duration");
            return _routes.ToArray();
        }

        public void Dispose()
        {
            _listener.Dispose();
            _recorded.Dispose();
        }
    }

    private sealed class MarkingConvention : IPluginRouteConvention
    {
        public void Apply(IEndpointConventionBuilder pluginEndpoint)
        {
            pluginEndpoint.Add(endpoint => endpoint.Metadata.Add(new RouteMarker("host")));
            pluginEndpoint.AddEndpointFilter((invocation, next) =>
            {
                invocation.HttpContext.Response.Headers["X-Filtered"] = "around the handler";
                return next(invocation);
            });
        }
    }
}

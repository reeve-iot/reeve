using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Routes;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class PluginRouteAcknowledgementTests(ReeveApiFactory factory)
{
    private const string Body = "written by the plugin";
    private static readonly TimeSpan Wait = FencedReplica.Wait;

    private readonly Guid _instanceId = Guid.NewGuid();

    [Fact]
    public async Task A_plugin_route_whose_write_is_refused_or_unconfirmed_answers_as_a_host_route_until_its_handler_writes_its_body()
    {
        await factory.ResetDatabaseAsync();
        var probe = new ClusterWriteProbe();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        var routes = replica.Services.GetRequiredService<PluginInstanceRoutes>();
        var host = replica.Services;
        var set = routes.Capture(_instanceId, new RoutesPlugin(builder =>
        {
            builder.Map("acknowledged", ["POST"], async context =>
            {
                await CommitAsync(host, context);
                await context.Response.WriteAsync(Body);
            }, Anyone);
            builder.Map("throws", ["POST"], async context =>
            {
                await GateAsync(probe, "throws", context);
                await CommitAsync(host, context);
            }, Anyone);
            builder.Map("refused-writes-nothing", ["POST"], async context =>
            {
                await GateAsync(probe, "refused-writes-nothing", context);
                await CommitRefusedAsync(host, context);
            }, Anyone);
            builder.Map("refused-writes-its-body", ["POST"], async context =>
            {
                await GateAsync(probe, "refused-writes-its-body", context);
                await CommitRefusedAsync(host, context);
                await context.Response.WriteAsync(Body);
            }, Anyone);
            builder.Map("refused-leaves-its-body-unflushed", ["POST"], async context =>
            {
                await GateAsync(probe, "refused-leaves-its-body-unflushed", context);
                await CommitRefusedAsync(host, context);
                WriteUnflushed(context);
            }, Anyone);
            builder.Map("unconfirmed-writes-nothing", ["POST"], async context =>
            {
                await CommitAsync(host, context);
                await GateAsync(probe, "unconfirmed-writes-nothing", context);
                await CommitRefusedAsync(host, context);
            }, Anyone);
            builder.Map("unconfirmed-writes-its-body", ["POST"], async context =>
            {
                await CommitAsync(host, context);
                await GateAsync(probe, "unconfirmed-writes-its-body", context);
                await CommitRefusedAsync(host, context);
                await context.Response.WriteAsync(Body);
            }, Anyone);
            builder.Map("unconfirmed-leaves-its-body-unflushed", ["POST"], async context =>
            {
                await CommitAsync(host, context);
                await GateAsync(probe, "unconfirmed-leaves-its-body-unflushed", context);
                await CommitRefusedAsync(host, context);
                WriteUnflushed(context);
            }, Anyone);
        }));
        set.Refusal.Should().BeNull();
        routes.Publish(_instanceId, set);

        using var acknowledged = await replica.Client.PostAsync(Path("acknowledged"), content: null).WaitAsync(Wait);
        acknowledged.StatusCode.Should().Be(HttpStatusCode.OK);
        (await acknowledged.Content.ReadAsStringAsync()).Should().Be(Body);

        string[] gated =
        [
            "throws", "refused-writes-nothing", "refused-writes-its-body", "refused-leaves-its-body-unflushed",
            "unconfirmed-writes-nothing", "unconfirmed-writes-its-body", "unconfirmed-leaves-its-body-unflushed",
        ];
        var pending = gated.ToDictionary(name => name, name => replica.Client.PostAsync(Path(name), content: null));
        foreach (var name in gated)
            await probe.Entered(name).WaitAsync(Wait);
        await replica.FenceAsync();
        probe.Release();
        var answers = new Dictionary<string, HttpResponseMessage>();
        foreach (var (name, request) in pending)
            answers[name] = await request.WaitAsync(Wait);

        try
        {
            foreach (var name in new[] { "throws", "refused-writes-nothing" })
                await ShouldBeEnvelopeAsync(answers[name], HttpStatusCode.ServiceUnavailable, "write_refused");
            await ShouldBeEnvelopeAsync(answers["unconfirmed-writes-nothing"], HttpStatusCode.Accepted, "write_unconfirmed");

            foreach (var name in new[] { "refused-writes-its-body", "refused-leaves-its-body-unflushed" })
            {
                var refusedWithBody = answers[name];
                refusedWithBody.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, name);
                refusedWithBody.Headers.RetryAfter.Should().NotBeNull(name);
                (await refusedWithBody.Content.ReadAsStringAsync()).Should().Be(Body, name);
            }

            foreach (var name in new[] { "unconfirmed-writes-its-body", "unconfirmed-leaves-its-body-unflushed" })
            {
                var unconfirmedWithBody = answers[name];
                unconfirmedWithBody.StatusCode.Should().Be(HttpStatusCode.Accepted, name);
                (await unconfirmedWithBody.Content.ReadAsStringAsync()).Should().Be(Body, name);
            }
        }
        finally
        {
            foreach (var answer in answers.Values)
                answer.Dispose();
        }
    }

    private static async Task ShouldBeEnvelopeAsync(HttpResponseMessage response, HttpStatusCode status, string errorCode)
    {
        response.StatusCode.Should().Be(status);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("errorCode").GetString().Should().Be(errorCode);
    }

    private static void WriteUnflushed(HttpContext context)
    {
        context.Response.ContentType = "text/plain";
        context.Response.BodyWriter.Write(Encoding.UTF8.GetBytes(Body));
        context.Response.HasStarted.Should().BeFalse("the body waits in the writer until the host flushes it");
    }

    private static async Task GateAsync(ClusterWriteProbe probe, string name, HttpContext context)
    {
        probe.MarkEntered(name);
        await probe.Gate.WaitAsync(context.RequestAborted);
    }

    private static async Task CommitRefusedAsync(IServiceProvider host, HttpContext context)
    {
        var commit = () => CommitAsync(host, context);
        await commit.Should().ThrowAsync<InvalidOperationException>();
    }

    private static readonly PluginRouteOptions Anyone = new() { AllowAnonymous = true };

    private string Path(string relative) => $"/api/plugin/{_instanceId:D}/{relative}";

    private static async Task CommitAsync(IServiceProvider host, HttpContext context)
    {
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using var connection = new NpgsqlConnection(services.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase"));
        await connection.OpenAsync(context.RequestAborted);
        await using var transaction = await connection.BeginTransactionAsync(context.RequestAborted);
        await services.GetRequiredService<IChangeLog>().AppendAsync(transaction, [new ChangeEntry("probe", "k")], context.RequestAborted);
        await transaction.CommitAsync(context.RequestAborted);
    }

    private sealed class RoutesPlugin(Action<IPluginRouteBuilder> map) : IPluginRoutes
    {
        public void MapRoutes(IPluginRouteBuilder routes) => map(routes);
    }
}

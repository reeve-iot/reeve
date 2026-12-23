using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Api.Hubs;
using Xunit;

namespace Reeve.Api.Tests.Hubs;

public sealed class HubRefusalWhileStoppingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_stopping_replica_refuses_new_live_connections_and_still_answers_requests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        await using var app = builder.Build();
        app.UseHubRefusalWhileStopping();
        app.MapHub<EmptyHub>("/hub");
        app.MapGet("/page", () => "page");
        await app.StartAsync(Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        (await NegotiateAsync(client)).Should().Be(HttpStatusCode.OK);

        app.Lifetime.StopApplication();

        (await NegotiateAsync(client)).Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetStringAsync("/page", Token)).Should().Be("page");
    }

    private static async Task<HttpStatusCode> NegotiateAsync(HttpClient client)
    {
        using var answer = await client.PostAsync("/hub/negotiate?negotiateVersion=1", null, Token);
        return answer.StatusCode;
    }

    private sealed class EmptyHub : Hub;
}

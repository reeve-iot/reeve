using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text;

namespace Reeve.Api.IntegrationTests;

public sealed class FakeMediaPlane : IAsyncDisposable
{
    public const string Answer = "v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\nm=video 8189 UDP/TLS/RTP/SAVPF 96\r\n";

    public const string Credential = "reeve:integration-plane-password";

    private readonly ConcurrentQueue<string> registered = new();
    private readonly ConcurrentQueue<(string Path, string Sdp)> offers = new();
    private readonly ConcurrentQueue<string> deleted = new();
    private readonly ConcurrentDictionary<string, string> paths = new();
    private WebApplication app = null!;

    public IReadOnlyCollection<string> Registered => registered.ToArray();

    public IReadOnlyCollection<(string Path, string Sdp)> Offers => offers.ToArray();

    public IReadOnlyCollection<string> Deleted => deleted.ToArray();

    internal static async Task<FakeMediaPlane> StartAsync(int port)
    {
        var plane = new FakeMediaPlane();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddLogging(logging => logging.ClearProviders());
        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Credential));
            if (context.Request.Headers.Authorization != expected)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context);
        });

        app.MapPost("/v3/config/paths/add/{name}", (string name) =>
        {
            if (!plane.paths.TryAdd(name, name))
            {
                return Results.BadRequest();
            }

            plane.registered.Enqueue(name);
            return Results.Ok();
        });

        app.MapGet("/v3/config/paths/get/{name}", (string name) =>
            plane.paths.ContainsKey(name) ? Results.Json(new { name, source = name }) : Results.NotFound());

        app.MapDelete("/v3/config/paths/delete/{name}", (string name) =>
        {
            plane.paths.TryRemove(name, out _);
            return Results.Ok();
        });

        app.MapPost("/{name}/whep", async (string name, HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            plane.offers.Enqueue((name, await reader.ReadToEndAsync()));
            context.Response.Headers.Location = $"/{name}/whep/viewer-1";
            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.ContentType = "application/sdp";
            await context.Response.WriteAsync(Answer);
        });

        app.MapDelete("/{name}/whep/{session}", (string name, string session) =>
        {
            plane.deleted.Enqueue($"{name}/{session}");
            return Results.Ok();
        });

        await app.StartAsync();
        plane.app = app;
        return plane;
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}

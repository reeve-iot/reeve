using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class LocalHttpTarget : IAsyncDisposable
{
    private readonly WebApplication application;

    private readonly ConcurrentQueue<string> authorizations;

    private LocalHttpTarget(WebApplication application, ConcurrentQueue<string> authorizations)
    {
        this.application = application;
        this.authorizations = authorizations;
    }

    public IReadOnlyList<string> Authorizations => [.. authorizations];

    public static async Task<LocalHttpTarget> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var application = builder.Build();
        var authorizations = new ConcurrentQueue<string>();
        application.MapGet("/", (HttpRequest request) =>
        {
            authorizations.Enqueue(request.Headers.Authorization.ToString());
            return Results.Ok();
        });
        await application.StartAsync();
        return new LocalHttpTarget(application, authorizations);
    }

    public string UrlAt(string host) => new UriBuilder("http", host, new Uri(application.Urls.Single()).Port).Uri.ToString();

    public ValueTask DisposeAsync() => application.DisposeAsync();
}

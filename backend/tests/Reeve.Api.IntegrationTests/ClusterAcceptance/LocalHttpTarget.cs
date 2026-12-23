using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class LocalHttpTarget : IAsyncDisposable
{
    private readonly WebApplication application;

    private LocalHttpTarget(WebApplication application) => this.application = application;

    public static async Task<LocalHttpTarget> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var application = builder.Build();
        application.MapGet("/", () => Results.Ok());
        await application.StartAsync();
        return new LocalHttpTarget(application);
    }

    public string UrlAt(string host) => new UriBuilder("http", host, new Uri(application.Urls.Single()).Port).Uri.ToString();

    public ValueTask DisposeAsync() => application.DisposeAsync();
}

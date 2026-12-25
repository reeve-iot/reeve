using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Tests.Python;

internal sealed class PythonTestMirror : IAsyncDisposable
{
    private readonly WebApplication app;

    private PythonTestMirror(WebApplication app)
    {
        this.app = app;
    }

    public string Address => $"{app.Urls.Single()}/files/python";

    public static async Task<PythonTestMirror> StartAsync(PythonTestArchive archive)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(static options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Run(async context =>
        {
            try
            {
                await context.Response.Body.WriteAsync(await archive.ReadAsync(new Uri(context.Request.GetEncodedUrl()), context.RequestAborted));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
        });
        await app.StartAsync();
        return new PythonTestMirror(app);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();
}

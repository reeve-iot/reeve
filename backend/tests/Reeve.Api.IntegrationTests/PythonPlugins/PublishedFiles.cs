using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Reeve.Api.IntegrationTests.PythonPlugins;

internal sealed class PublishedFiles : IAsyncDisposable
{
    private const string Repository = "acme/python-lamp";
    private const string ManifestMediaType = "application/vnd.oci.image.manifest.v1+json";

    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, (string MediaType, byte[] Content)> files = new(StringComparer.Ordinal);
    private readonly List<string> tags = [];

    private PublishedFiles(WebApplication app)
    {
        this.app = app;
        app.Run(async context =>
        {
            if (!files.TryGetValue(context.Request.Path.Value!, out var file))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = file.MediaType;
            context.Response.ContentLength = file.Content.Length;
            context.Response.Headers["Docker-Content-Digest"] = Digest(file.Content);
            if (HttpMethods.IsGet(context.Request.Method))
            {
                await context.Response.Body.WriteAsync(file.Content, context.RequestAborted);
            }
        });
    }

    public string Registry => new Uri(app.Urls.Single()).Authority;

    public string PluginRepository => $"{Registry}/{Repository}";

    public string PythonMirror => $"{app.Urls.Single()}/python";

    public static async Task<PublishedFiles> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(static options => options.Listen(IPAddress.Loopback, 0));
        var published = new PublishedFiles(builder.Build());
        await published.app.StartAsync();
        return published;
    }

    public void PublishPython(string name, byte[] archive)
    {
        files[$"/python/{name}"] = ("application/gzip", archive);
        files["/python/SHA256SUMS"] = ("text/plain", Encoding.ASCII.GetBytes($"{NativePackage.Hash(archive)}  {name}\n"));
    }

    public void PublishPlugin(string version, string manifest, byte[] layer)
    {
        var oci = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            mediaType = ManifestMediaType,
            config = Blob("application/vnd.reeve.plugin.config.v1+json", Encoding.UTF8.GetBytes(manifest)),
            layers = new[] { Blob("application/vnd.reeve.plugin.layer.v1.tar", layer) },
        });
        files[$"/v2/{Repository}/manifests/{version}"] = (ManifestMediaType, oci);
        files[$"/v2/{Repository}/manifests/{Digest(oci)}"] = (ManifestMediaType, oci);
        tags.Add(version);
        files[$"/v2/{Repository}/tags/list"] = ("application/json", JsonSerializer.SerializeToUtf8Bytes(new { name = Repository, tags }));
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    private object Blob(string mediaType, byte[] content)
    {
        files[$"/v2/{Repository}/blobs/{Digest(content)}"] = ("application/octet-stream", content);
        return new { mediaType, digest = Digest(content), size = content.Length };
    }

    private static string Digest(byte[] content) => $"sha256:{NativePackage.Hash(content)}";
}

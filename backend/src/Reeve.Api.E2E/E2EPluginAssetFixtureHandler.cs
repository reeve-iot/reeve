using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;

namespace Reeve.Api.E2E;

internal sealed partial class E2EPluginAssetFixtureHandler(ILogger<E2EPluginAssetFixtureHandler> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri
            && request.Method == HttpMethod.Get
            && E2EStubPlugin.FromAssetUrl(uri) is { } stub)
        {
            var binary = stub.Build();
            LogStubBinaryReturned(logger, binary.Length, uri);

            var content = new ByteArrayContent(binary);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = binary.Length;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
                RequestMessage = request,
            };
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "E2E plugin fixture: returning stub binary ({Bytes} bytes) for {Url}")]
    private static partial void LogStubBinaryReturned(ILogger logger, int bytes, Uri url);
}

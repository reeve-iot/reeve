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
            && E2EPluginFixture.AssetUrlPattern.IsMatch(uri.ToString()))
        {
            LogStubBinaryReturned(logger, E2EPluginFixture.StubBinary.Length, uri);

            var content = new ByteArrayContent([.. E2EPluginFixture.StubBinary]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = E2EPluginFixture.StubBinary.Length;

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

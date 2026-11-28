using System.Net.Http;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests;

internal sealed class TestHttpEgress(IHttpClientFactory factory) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
        => factory.CreateClient(string.Empty);
}

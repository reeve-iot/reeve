using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Api.IntegrationTests;

internal sealed class ForwardingPluginOAuthEgress(Func<HttpMessageHandler> handler) : IPluginOAuthEgress
{
    public bool AdmitsTokenEndpoint(IReadOnlyCollection<string> grantedHosts, Uri tokenEndpoint) => true;

    public HttpClient CreateTokenClient(string pluginTypeId, Guid pluginInstanceId, IReadOnlyCollection<string> grantedHosts) =>
        new(handler(), disposeHandler: true) { Timeout = PluginOAuthEgress.RequestTimeout };
}

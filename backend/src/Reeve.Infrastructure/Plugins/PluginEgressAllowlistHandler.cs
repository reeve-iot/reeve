using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginEgressAllowlistHandler : DelegatingHandler
{
    internal const string DeniedMessage = "Plugin '{PluginTypeId}' egress to host {Host} denied: not on the granted network allowlist.";

    private readonly PluginEgressScope _scope;
    private readonly string _pluginTypeId;
    private readonly ILogger _logger;

    public PluginEgressAllowlistHandler(PluginEgressScope scope, string pluginTypeId, ILogger logger)
    {
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _pluginTypeId = pluginTypeId;
        _logger = logger;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is required.");
        if (!Admits(_scope, uri))
        {
            _logger.LogWarning(DeniedMessage, _pluginTypeId, uri.Host);
            throw new PluginEgressNotAllowedException(uri.Host);
        }
        return base.SendAsync(request, cancellationToken);
    }

    internal static bool Admits(PluginEgressScope scope, Uri uri) => scope.Admits(uri.Host, uri.Port);
}

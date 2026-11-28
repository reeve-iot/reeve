using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Plugins;

public sealed class GitHubAuthHandler(IOptionsMonitor<PluginsOptions> options) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization == null)
        {
            var token = options.CurrentValue.GitHubToken;
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return base.SendAsync(request, cancellationToken);
    }
}

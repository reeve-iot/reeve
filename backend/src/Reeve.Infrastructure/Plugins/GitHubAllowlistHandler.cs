using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Plugins;

public sealed class GitHubAllowlistHandler : DelegatingHandler
{
    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "codeload.github.com",
    };

    private readonly ILogger<GitHubAllowlistHandler> logger;
    private readonly string? maskedTokenHash;

    public GitHubAllowlistHandler(IOptions<PluginsOptions> options, ILogger<GitHubAllowlistHandler> logger)
    {
        this.logger = logger;
        var token = options.Value.GitHubToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(token);
            var hash = System.Security.Cryptography.SHA256.HashData(bytes);
            maskedTokenHash = Convert.ToHexString(hash).Substring(0, 6).ToLowerInvariant();
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is required.");

        if (!AllowedHosts.Contains(uri.Host))
        {
            logger.LogWarning("Refusing plugin-sync outbound call to disallowed host {Host}.", uri.Host);
            throw new HttpRequestException($"Host '{uri.Host}' is not on the GitHub allowlist.");
        }

        return base.SendAsync(request, cancellationToken);
    }

    public string? TokenFingerprint => maskedTokenHash;
}

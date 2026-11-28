using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class WebOidcAuthenticator : IOidcAuthenticator
{
    public async Task<Uri> AuthenticateAsync(Uri startUri, Uri callbackUri, CancellationToken cancellationToken = default)
    {
        var result = await WebAuthenticator.Default.AuthenticateAsync(startUri, callbackUri);
        var query = string.Join("&", result.Properties.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return new Uri($"{callbackUri.Scheme}://{callbackUri.Host}?{query}");
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Cluster;

public sealed class PoolBackendClient(HttpClient http, Uri backend, string token, Action<int> exit)
{
    private readonly AuthenticationHeaderValue authorization = new("Bearer", token);

    internal static PoolBackendClient ForSettings(PoolConnectSettings settings, HttpClient http, Action<int> exit) =>
        new(http, settings.BackendHttpBase, settings.Token, exit);

    public Task<PoolBackendReply> PostAsync(string route, CancellationToken cancellationToken) =>
        SendAsync(route, null, cancellationToken);

    public Task<PoolBackendReply> PostAsync<TRequest>(
        string route, TRequest request, JsonTypeInfo<TRequest> typeInfo, CancellationToken cancellationToken) =>
        SendAsync(route, PoolJsonContent.Create(request, typeInfo), cancellationToken);

    private async Task<PoolBackendReply> SendAsync(string route, HttpContent? content, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(route)) { Content = content };
        message.Headers.Authorization = authorization;
        using var response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => Revoked(),
            HttpStatusCode.Conflict => new PoolBackendReply.Conflicted(body),
            _ when response.IsSuccessStatusCode => new PoolBackendReply.Succeeded(body),
            _ => throw new PoolBackendException(response.StatusCode, route),
        };
    }

    private PoolBackendReply Revoked()
    {
        exit(PoolHostExitCodes.TokenRevoked);
        throw new PoolTokenRevokedException();
    }

    private Uri Endpoint(string route) =>
        new UriBuilder(backend) { Path = backend.AbsolutePath.TrimEnd('/') + route }.Uri;
}

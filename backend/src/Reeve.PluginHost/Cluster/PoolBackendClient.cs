using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.PluginHost.Cluster;

public sealed class PoolBackendClient(HttpClient http, Uri backend, string token, Action<int> exit)
{
    private readonly AuthenticationHeaderValue authorization = new("Bearer", token);

    private int revoked;

    public string TokenFingerprint { get; } = PoolTokenFingerprint.OfToken(token);

    internal static PoolBackendClient ForSettings(PoolConnectSettings settings, HttpClient http, Action<int> exit) =>
        new(http, settings.Url, settings.Token, exit);

    public Task<PoolBackendReply.Succeeded> PostAsync(string route, CancellationToken cancellationToken) =>
        SucceededAsync(route, null, cancellationToken);

    public Task<PoolBackendReply.Succeeded> PostAsync<TRequest>(
        string route, TRequest request, JsonTypeInfo<TRequest> typeInfo, CancellationToken cancellationToken) =>
        SucceededAsync(route, PoolJsonContent.Create(request, typeInfo), cancellationToken);

    public Task<PoolBackendReply> PostOrConflictAsync<TRequest>(
        string route, TRequest request, JsonTypeInfo<TRequest> typeInfo, CancellationToken cancellationToken) =>
        SendAsync(route, PoolJsonContent.Create(request, typeInfo), cancellationToken);

    private async Task<PoolBackendReply.Succeeded> SucceededAsync(string route, HttpContent? content, CancellationToken cancellationToken) =>
        (await SendAsync(route, content, cancellationToken).ConfigureAwait(false))
            .RequireSucceeded(_ => new PoolBackendException(HttpStatusCode.Conflict, route));

    private async Task<PoolBackendReply> SendAsync(string route, HttpContent? content, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref revoked) == 1)
        {
            throw new PoolTokenRevokedException();
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint(route)) { Content = content };
        message.Headers.Authorization = authorization;
        using var response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => Revoked(),
            HttpStatusCode.BadRequest => throw new PoolBackendRejectedException(route, Encoding.UTF8.GetString(body)),
            HttpStatusCode.Conflict => new PoolBackendReply.Conflicted(body),
            _ when response.IsSuccessStatusCode => new PoolBackendReply.Succeeded(body),
            _ => throw new PoolBackendException(response.StatusCode, route),
        };
    }

    private PoolBackendReply Revoked()
    {
        if (Interlocked.Exchange(ref revoked, 1) == 0)
        {
            exit(PoolHostExitCodes.TokenRevoked);
        }

        throw new PoolTokenRevokedException();
    }

    private Uri Endpoint(string route) =>
        new UriBuilder(backend) { Path = backend.AbsolutePath.TrimEnd('/') + route }.Uri;
}

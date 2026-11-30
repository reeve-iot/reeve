using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class OciArtifactClientTokenCacheTests
{
    private const string Registry = "ghcr.io";
    private const string Repository = "reeve/reeve-plugin-matter";
    private const string Realm = "https://gitlab.com/jwt/auth";

    private static string Digest(byte[] content) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string ManifestWithConfig(string configDigest, int configSize, string layerDigest, int layerSize) =>
        $$"""
        {"schemaVersion":2,
         "config":{"mediaType":"application/vnd.reeve.plugin.config.v1+json","digest":"{{configDigest}}","size":{{configSize}}},
         "layers":[{"mediaType":"application/vnd.reeve.plugin.layer.v1.tar","digest":"{{layerDigest}}","size":{{layerSize}}}]}
        """;

    private sealed class MutableClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(route(request));
        }
    }

    private static OciArtifactClient Client(RouteHandler handler, OciRegistryTokenCache cache) =>
        new(new HttpClient(handler),
            new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())),
            cache,
            NullLogger<OciArtifactClient>.Instance);

    private static HttpResponseMessage BearerChallenge()
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
            $"Bearer realm=\"{Realm}\",service=\"container_registry\",scope=\"repository:{Repository}:pull\"");
        return resp;
    }

    private static RouteHandler PrivateRegistry(
        byte[] configJson,
        string layerDigest,
        Func<string?, string> mint,
        Action? onTokenFetch = null,
        Func<string, bool>? accepts = null,
        int expiresIn = 300)
    {
        var configDigest = Digest(configJson);
        return new RouteHandler(req =>
        {
            var uri = req.RequestUri!;
            var auth = req.Headers.Authorization;

            if (uri.Host == "gitlab.com")
            {
                onTokenFetch?.Invoke();
                var basic = auth is { Scheme: "Basic" } a
                    ? Encoding.UTF8.GetString(Convert.FromBase64String(a.Parameter!))
                    : null;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"token":"{{mint(basic)}}","expires_in":{{expiresIn}}}"""),
                };
            }

            var presented = auth is { Scheme: "Bearer" } ? auth.Parameter : null;
            var ok = presented != null
                && presented.StartsWith("jwt-", StringComparison.Ordinal)
                && (accepts?.Invoke(presented) ?? true);
            if (!ok) return BearerChallenge();

            if (uri.AbsolutePath.Contains("/manifests/"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(ManifestWithConfig(configDigest, configJson.Length, layerDigest, 9)) };
            if (uri.AbsolutePath.EndsWith($"/blobs/{configDigest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(configJson) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    [Fact]
    public async Task Walking_many_tags_mints_one_registry_token_not_one_per_tag()
    {
        const int tagCount = 20;
        var configJson = Encoding.UTF8.GetBytes("""{"pluginTypeId":"matter","dllAssetName":"Matter.dll"}""");
        var tokenFetches = 0;
        var handler = PrivateRegistry(configJson, Digest(Encoding.UTF8.GetBytes("TAR-BYTES")),
            mint: _ => "jwt-1", onTokenFetch: () => tokenFetches++);

        var client = Client(handler, new OciRegistryTokenCache(new MutableClock(DateTimeOffset.UnixEpoch)));
        for (var i = 0; i < tagCount; i++)
            await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:2.11.{i}", "glpat-secret");

        tokenFetches.Should().Be(1,
            "a repository-scoped token covers the whole tag walk — re-minting per tag is what made a 45-tag sync take four minutes");

        handler.Requests.Count(r => r.RequestUri!.Host == Registry).Should().Be(
            2 * tagCount + 1,
            "after the one priming 401 each tag costs exactly a manifest GET and a config-blob GET");
    }

    [Fact]
    public async Task Does_not_share_a_cached_token_between_different_credentials()
    {
        var configJson = Encoding.UTF8.GetBytes("""{"pluginTypeId":"matter"}""");
        var handler = PrivateRegistry(configJson, Digest(Encoding.UTF8.GetBytes("TAR-BYTES")),
            mint: basic => basic == "oauth2:cred-a" ? "jwt-a" : "jwt-b");

        var cache = new OciRegistryTokenCache(new MutableClock(DateTimeOffset.UnixEpoch));
        var client = Client(handler, cache);

        await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.0", "cred-a");
        var afterFirst = handler.Requests.Count;
        await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.0", "cred-b");

        handler.Requests.Skip(afterFirst)
            .Should().NotContain(r => r.Headers.Authorization != null && r.Headers.Authorization.Parameter == "jwt-a",
                "the token minted for cred-a must never be presented on behalf of cred-b");
        handler.Requests.Skip(afterFirst).Should().Contain(r => r.RequestUri!.Host == "gitlab.com",
            "a second credential must trigger its own token exchange");
    }

    [Fact]
    public async Task Anonymous_pull_does_not_borrow_a_credentialed_token()
    {
        var configJson = Encoding.UTF8.GetBytes("""{"pluginTypeId":"matter"}""");
        var handler = PrivateRegistry(configJson, Digest(Encoding.UTF8.GetBytes("TAR-BYTES")),
            mint: basic => basic == null ? "jwt-anon" : "jwt-cred");

        var cache = new OciRegistryTokenCache(new MutableClock(DateTimeOffset.UnixEpoch));
        var client = Client(handler, cache);

        await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.0", "glpat-secret");
        var afterFirst = handler.Requests.Count;
        await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.0", token: null);

        handler.Requests.Skip(afterFirst)
            .Should().NotContain(r => r.Headers.Authorization != null && r.Headers.Authorization.Parameter == "jwt-cred",
                "an anonymous pull must never pick up the token minted for a stored credential");
    }

    [Fact]
    public async Task Re_mints_the_token_when_the_registry_rejects_the_cached_one()
    {
        var configJson = Encoding.UTF8.GetBytes("""{"pluginTypeId":"matter"}""");
        var minted = 0;
        var revoked = false;
        var handler = PrivateRegistry(configJson, Digest(Encoding.UTF8.GetBytes("TAR-BYTES")),
            mint: _ => $"jwt-{++minted}",
            accepts: presented => presented != "jwt-1" || !revoked);

        var client = Client(handler, new OciRegistryTokenCache(new MutableClock(DateTimeOffset.UnixEpoch)));
        await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.0", "glpat-secret");
        revoked = true;

        var desc = await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.1", "glpat-secret");

        desc.ConfigBlob.Should().Equal(configJson, "a rejected cached token must self-heal via a fresh exchange, not fail the pull");
        minted.Should().Be(2);
    }

    [Fact]
    public async Task Stops_reusing_a_token_once_its_advertised_lifetime_has_passed()
    {
        var configJson = Encoding.UTF8.GetBytes("""{"pluginTypeId":"matter"}""");
        var tokenFetches = 0;
        var handler = PrivateRegistry(configJson, Digest(Encoding.UTF8.GetBytes("TAR-BYTES")),
            mint: _ => "jwt-1", onTokenFetch: () => tokenFetches++, expiresIn: 300);

        var clock = new MutableClock(DateTimeOffset.UnixEpoch);
        var client = Client(handler, new OciRegistryTokenCache(clock));

        await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.0", "glpat-secret");
        tokenFetches.Should().Be(1);

        clock.UtcNow = clock.UtcNow.AddSeconds(301);
        await client.GetPluginDescriptorAsync($"{Registry}/{Repository}:1.0.1", "glpat-secret");

        tokenFetches.Should().Be(2, "the cache must honour the token's expires_in rather than pin a stale token");
    }
}

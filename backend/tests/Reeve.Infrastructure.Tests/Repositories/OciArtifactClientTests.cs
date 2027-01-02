using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Repositories;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public class OciArtifactClientTests
{
    private static string Digest(byte[] content) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string Manifest(string digest, int size, string mediaType = "application/vnd.reeve.plugin.v1") =>
        $$"""{"schemaVersion":2,"layers":[{"mediaType":"{{mediaType}}","digest":"{{digest}}","size":{{size}}}]}""";

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(route(request));
        }
    }

    private sealed class FixedClock : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private static RepositoryHostPolicyOptions PlainHttpExample => new() { PlainHttpRegistries = ["registry.example.com:5000"] };

    private static OciArtifactClient Client(RouteHandler handler, RepositoryHostPolicyOptions? hostOptions = null) =>
        new(new HttpClient(handler),
            new RepositoryHostPolicy(Options.Create(hostOptions ?? new RepositoryHostPolicyOptions())),
            new OciRegistryTokenCache(new FixedClock()),
            NullLogger<OciArtifactClient>.Instance);

    [Fact]
    public async Task Pulls_and_verifies_artifact_with_bearer_token()
    {
        var content = Encoding.UTF8.GetBytes("PLUGIN-DLL-BYTES");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/manifests/1.0.0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            if (path.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await Client(handler).PullArtifactAsync("ghcr.io/acme/plugin:1.0.0", "my-token");

        result.Content.Should().Equal(content);
        result.Digest.Should().Be(digest);
        result.MediaType.Should().Be("application/vnd.reeve.plugin.v1");
        handler.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Headers.Authorization!.Parameter == "my-token");
    }

    [Fact]
    public async Task Performs_anonymous_bearer_challenge_exchange()
    {
        var content = Encoding.UTF8.GetBytes("X");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("/token"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"exchanged-token"}""") };

            var hasAuth = req.Headers.Authorization?.Parameter == "exchanged-token";
            if (uri.AbsolutePath.EndsWith("/manifests/1.0.0"))
            {
                if (!hasAuth)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
                        "Bearer realm=\"https://auth.example/token\",service=\"reg\",scope=\"repository:acme/plugin:pull\"");
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            }
            if (uri.AbsolutePath.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await Client(handler).PullArtifactAsync("ghcr.io/acme/plugin:1.0.0", token: null);

        result.Digest.Should().Be(digest);
        handler.Requests.Should().Contain(r => r.RequestUri!.AbsoluteUri.Contains("auth.example/token")
            && r.RequestUri.Query.Contains("scope="));
    }

    [Fact]
    public async Task Pulls_over_plain_http_when_registry_is_on_the_plain_http_allowlist()
    {
        var content = Encoding.UTF8.GetBytes("PLUGIN");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/manifests/1.0.0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            if (path.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = Client(handler, PlainHttpExample);
        var result = await client.PullArtifactAsync("registry.example.com:5000/acme/spotify:1.0.0", "t");

        result.Digest.Should().Be(digest);
        handler.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.RequestUri!.Scheme == "http");
    }

    [Fact]
    public async Task Https_still_used_for_a_registry_not_on_the_plain_http_allowlist()
    {
        var content = Encoding.UTF8.GetBytes("PLUGIN");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/manifests/1.0.0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            if (path.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await Client(handler).PullArtifactAsync("ghcr.io/acme/plugin:1.0.0", "t");
        handler.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.RequestUri!.Scheme == "https");
    }

    [Fact]
    public async Task Presents_credential_as_basic_to_the_challenge_realm_for_a_private_registry()
    {
        const string pat = "glpat-secret-token";
        string? observedRealmBasic = null;
        var content = Encoding.UTF8.GetBytes("X");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("/jwt/auth"))
            {
                observedRealmBasic = req.Headers.Authorization is { Scheme: "Basic" } a ? a.Parameter : null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"minted-jwt"}""") };
            }
            var hasJwt = req.Headers.Authorization?.Parameter == "minted-jwt";
            if (uri.AbsolutePath.EndsWith("/manifests/1.0.0"))
            {
                if (!hasJwt)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
                        "Bearer realm=\"https://gitlab.example/jwt/auth\",service=\"container_registry\",scope=\"repository:reeve/spotify:pull\"");
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            }
            if (uri.AbsolutePath.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await Client(handler).PullArtifactAsync("ghcr.io/acme/spotify:1.0.0", pat);

        result.Digest.Should().Be(digest);
        observedRealmBasic.Should().NotBeNull("the realm must receive the credential as Basic");
        Encoding.UTF8.GetString(Convert.FromBase64String(observedRealmBasic!)).Should().Be($"oauth2:{pat}");
    }

    [Fact]
    public async Task Never_sends_the_raw_credential_over_a_plain_http_registry()
    {
        const string pat = "glpat-raw-secret";
        var rawPatSeenByRegistry = false;
        string? realmBasic = null;
        var content = Encoding.UTF8.GetBytes("X");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var uri = req.RequestUri!;
            var auth = req.Headers.Authorization;
            if (uri.Host == "gitlab.com")
            {
                realmBasic = auth is { Scheme: "Basic" } ? auth.Parameter : null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"jwt"}""") };
            }
            if (auth is { Scheme: "Bearer" } && auth.Parameter == pat) rawPatSeenByRegistry = true;
            var hasJwt = auth?.Parameter == "jwt";
            if (uri.AbsolutePath.EndsWith("/manifests/1.0.0"))
            {
                if (!hasJwt)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
                        "Bearer realm=\"https://gitlab.com/jwt/auth\",service=\"container_registry\"");
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            }
            if (uri.AbsolutePath.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await Client(handler, PlainHttpExample).PullArtifactAsync("registry.example.com:5000/acme/spotify:1.0.0", pat);

        result.Digest.Should().Be(digest);
        rawPatSeenByRegistry.Should().BeFalse("the raw PAT must never be sent to a plain-HTTP registry");
        Encoding.UTF8.GetString(Convert.FromBase64String(realmBasic!)).Should().Be($"oauth2:{pat}");
        handler.Requests.Where(r => r.RequestUri!.Scheme == "http")
            .Should().NotBeEmpty().And.OnlyContain(r => r.Headers.Authorization == null || r.Headers.Authorization!.Parameter == "jwt");
    }

    [Fact]
    public async Task Refuses_to_present_the_credential_to_a_non_https_realm()
    {
        var realmReceivedAnAuthHeader = false;
        var handler = new RouteHandler(req =>
        {
            var uri = req.RequestUri!;
            if (uri.Host == "evil.example")
            {
                realmReceivedAnAuthHeader = req.Headers.Authorization != null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"jwt"}""") };
            }
            if (uri.AbsolutePath.EndsWith("/manifests/1.0.0"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    "Bearer realm=\"http://evil.example/jwt/auth\",service=\"container_registry\"");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var act = () => Client(handler).PullArtifactAsync("registry.example.com/ns/p:1.0.0", "glpat-secret");

        await act.Should().ThrowAsync<OciPullException>();
        realmReceivedAnAuthHeader.Should().BeFalse("a credential must never be presented to a non-HTTPS realm");
    }

    [Theory]
    [InlineData("https://attacker.example/jwt/auth", false)]
    [InlineData("https://registry.lan/jwt/auth", true)]
    [InlineData("https://gitlab.com/jwt/auth", true)]
    [InlineData("https://auth.lan:8443/jwt/auth", true)]
    [InlineData("https://auth.lan/jwt/auth", false)]
    [InlineData("https://token.lan/jwt/auth", true)]
    public async Task A_plain_http_challenge_gets_the_credential_only_for_an_allowed_realm_and_asks_it_only_for_pull(string realm, bool presented)
    {
        string? realmBasic = null;
        string? realmScope = null;
        var content = Encoding.UTF8.GetBytes("X");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath == "/jwt/auth")
            {
                realmBasic = req.Headers.Authorization is { Scheme: "Basic" } a ? a.Parameter : null;
                realmScope = System.Web.HttpUtility.ParseQueryString(uri.Query)["scope"];
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"jwt"}""") };
            }
            var hasJwt = req.Headers.Authorization?.Parameter == "jwt";
            if (uri.AbsolutePath.EndsWith("/manifests/1.0.0"))
            {
                if (!hasJwt)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    resp.Headers.TryAddWithoutValidation("WWW-Authenticate", $"Bearer realm=\"{realm}\",service=\"registry\",scope=\"repository:other/x:push,pull\"");
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            }
            if (uri.AbsolutePath.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var client = Client(handler, new RepositoryHostPolicyOptions
        {
            AllowedHosts = ["github.com", "gitlab.com", "auth.lan:8443", "token.lan:443"],
            PlainHttpRegistries = ["registry.lan:5000"],
        });

        var act = () => client.PullArtifactAsync("registry.lan:5000/ns/p:1.0.0", "glpat-secret");

        if (presented)
        {
            (await act()).Digest.Should().Be(digest);
            Encoding.UTF8.GetString(Convert.FromBase64String(realmBasic!)).Should().Be("oauth2:glpat-secret");
            realmScope.Should().Be("repository:ns/p:pull", "the client only pulls, so it never asks the realm for more than the pull of its own repository");
        }
        else
        {
            await act.Should().ThrowAsync<OciPullException>();
            realmBasic.Should().BeNull("a realm a plain-HTTP challenge names on another host must not receive the credential");
        }
    }

    [Fact]
    public async Task Basic_realm_credential_honours_an_explicit_username()
    {
        string? observedRealmBasic = null;
        var content = Encoding.UTF8.GetBytes("X");
        var digest = Digest(content);
        var handler = new RouteHandler(req =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath.Contains("/jwt/auth"))
            {
                observedRealmBasic = req.Headers.Authorization is { Scheme: "Basic" } a ? a.Parameter : null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"jwt"}""") };
            }
            var hasJwt = req.Headers.Authorization?.Parameter == "jwt";
            if (uri.AbsolutePath.EndsWith("/manifests/1.0.0"))
            {
                if (!hasJwt)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
                        "Bearer realm=\"https://gitlab.example/jwt/auth\",service=\"container_registry\"");
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(digest, content.Length)) };
            }
            if (uri.AbsolutePath.EndsWith($"/blobs/{digest}"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await Client(handler).PullArtifactAsync("ghcr.io/ns/p:1.0.0", "deploy-bot:deploy-secret");

        Encoding.UTF8.GetString(Convert.FromBase64String(observedRealmBasic!)).Should().Be("deploy-bot:deploy-secret");
    }

    [Fact]
    public async Task Rejects_digest_mismatch()
    {
        var content = Encoding.UTF8.GetBytes("REAL");
        var wrongDigest = Digest(Encoding.UTF8.GetBytes("DIFFERENT"));
        var handler = new RouteHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/manifests/1.0.0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(wrongDigest, content.Length)) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        });

        var act = () => Client(handler).PullArtifactAsync("ghcr.io/acme/plugin:1.0.0", "t");
        await act.Should().ThrowAsync<OciPullException>().WithMessage("*digest mismatch*");
    }

    [Fact]
    public async Task Throws_on_missing_layers()
    {
        var handler = new RouteHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"schemaVersion":2,"layers":[]}""") });

        var act = () => Client(handler).PullArtifactAsync("ghcr.io/acme/plugin:1.0.0", "t");
        await act.Should().ThrowAsync<OciPullException>().WithMessage("*no layers*");
    }

    private static string ManifestWithConfig(string configDigest, int configSize, string layerDigest, int layerSize) =>
        $$"""
        {"schemaVersion":2,
         "config":{"mediaType":"application/vnd.reeve.plugin.config.v1+json","digest":"{{configDigest}}","size":{{configSize}}},
         "layers":[{"mediaType":"application/vnd.reeve.plugin.layer.v1.tar","digest":"{{layerDigest}}","size":{{layerSize}}}]}
        """;

    private static RouteHandler DescriptorRegistry(string manifestJson, string configDigest, byte[] servedConfig) => new(req =>
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path.EndsWith("/manifests/1.0.0"))
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson) };
            resp.Headers.TryAddWithoutValidation("Docker-Content-Digest", "sha256:" + new string('d', 64));
            return resp;
        }
        if (path.EndsWith($"/blobs/{configDigest}"))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(servedConfig) };
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    [Fact]
    public async Task GetPluginDescriptor_returns_config_blob_and_layer_digest()
    {
        var configJson = Encoding.UTF8.GetBytes("""{"pluginTypeId":"hello","dllAssetName":"Hello.dll"}""");
        var configDigest = Digest(configJson);
        var tar = Encoding.UTF8.GetBytes("TAR-BYTES");
        var layerDigest = Digest(tar);
        var manifestJson = ManifestWithConfig(configDigest, configJson.Length, layerDigest, tar.Length);

        var desc = await Client(DescriptorRegistry(manifestJson, configDigest, configJson))
            .GetPluginDescriptorAsync("ghcr.io/acme/plugin:1.0.0", "t");

        desc.ConfigBlob.Should().Equal(configJson);
        desc.LayerDigest.Should().Be(layerDigest);
        desc.LayerMediaType.Should().Be("application/vnd.reeve.plugin.layer.v1.tar");
        desc.ManifestDigest.Should().Be(Digest(Encoding.UTF8.GetBytes(manifestJson)),
            "the digest an index is compared with is the hash of the manifest served, not the one the registry reports");
    }

    [Fact]
    public async Task GetPluginDescriptor_refuses_a_config_blob_over_the_manifest_cap()
    {
        var configBlob = new byte[(int)Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes + 1];
        var configDigest = Digest(configBlob);
        var tar = Encoding.UTF8.GetBytes("TAR-BYTES");
        var manifestJson = ManifestWithConfig(configDigest, configBlob.Length, Digest(tar), tar.Length);

        var act = () => Client(DescriptorRegistry(manifestJson, configDigest, configBlob))
            .GetPluginDescriptorAsync("ghcr.io/acme/plugin:1.0.0", "t");

        var refusal = (await act.Should().ThrowAsync<OciBlobTooLargeException>()).Which;
        refusal.MaxBytes.Should().Be(Reeve.PluginPackaging.PluginManifestLimits.MaxManifestBytes);
        refusal.SizeBytes.Should().Be(configBlob.Length);
    }

    [Fact]
    public async Task GetPluginDescriptor_refuses_a_config_blob_that_does_not_hash_to_the_digest_the_manifest_names()
    {
        var configJson = Encoding.UTF8.GetBytes("""{"pluginTypeId":"hello","dllAssetName":"Hello.dll"}""");
        var configDigest = Digest(configJson);
        var tar = Encoding.UTF8.GetBytes("TAR-BYTES");
        var manifestJson = ManifestWithConfig(configDigest, configJson.Length, Digest(tar), tar.Length);
        var swapped = Encoding.UTF8.GetBytes("""{"pluginTypeId":"hello","dllAssetName":"Evil.dll"}""");

        var act = () => Client(DescriptorRegistry(manifestJson, configDigest, swapped))
            .GetPluginDescriptorAsync("ghcr.io/acme/plugin:1.0.0", "t");

        await act.Should().ThrowAsync<OciPullException>();
    }

    [Fact]
    public async Task PullBlob_verifies_digest()
    {
        var tar = Encoding.UTF8.GetBytes("TAR-BYTES");
        var layerDigest = Digest(tar);
        var handler = new RouteHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith($"/blobs/{layerDigest}")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tar) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));

        var bytes = await Client(handler).PullBlobAsync("ghcr.io/acme/plugin:1.0.0", layerDigest, "t");
        bytes.Should().Equal(tar);

        var wrong = () => Client(handler).PullBlobAsync("ghcr.io/acme/plugin:1.0.0", Digest(Encoding.UTF8.GetBytes("OTHER")), "t");
        await wrong.Should().ThrowAsync<OciPullException>();
    }

    private sealed class ExplodingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("the blob body was read");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            => throw new InvalidOperationException("the blob body was read");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => throw new InvalidOperationException("the blob body was read");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task PullBlob_refuses_a_declared_length_over_the_callers_cap_without_reading_the_body()
    {
        const long cap = 1024;
        const long declared = cap * 64;
        var layerDigest = Digest(Encoding.UTF8.GetBytes("TAR-BYTES"));
        var handler = new RouteHandler(_ =>
        {
            var content = new StreamContent(new ExplodingStream());
            content.Headers.ContentLength = declared;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var act = () => Client(handler).PullBlobAsync("ghcr.io/acme/plugin:1.0.0", layerDigest, "t", cap);

        var refusal = (await act.Should().ThrowAsync<OciBlobTooLargeException>()).Which;
        refusal.SizeBytes.Should().Be(declared);
        refusal.MaxBytes.Should().Be(cap);
    }

    [Fact]
    public async Task PullBlob_stops_mid_stream_when_the_declared_length_understates_the_body()
    {
        const long cap = 1024;
        var body = new byte[cap * 4];
        var layerDigest = Digest(body);
        var handler = new RouteHandler(_ =>
        {
            var content = new StreamContent(new MemoryStream(body, writable: false));
            content.Headers.ContentLength = 8;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var act = () => Client(handler).PullBlobAsync("ghcr.io/acme/plugin:1.0.0", layerDigest, "t", cap);

        var refusal = (await act.Should().ThrowAsync<OciBlobTooLargeException>()).Which;
        refusal.MaxBytes.Should().Be(cap);
        refusal.SizeBytes.Should().BeGreaterThan(cap);
    }

    [Fact]
    public async Task PullBlob_without_a_cap_keeps_the_clients_own_generous_limit()
    {
        var tar = Encoding.UTF8.GetBytes(new string('T', 4096));
        var layerDigest = Digest(tar);
        var handler = new RouteHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith($"/blobs/{layerDigest}")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tar) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));

        var bytes = await Client(handler).PullBlobAsync("ghcr.io/acme/plugin:1.0.0", layerDigest, "t");

        bytes.Should().Equal(tar);
    }

    [Fact]
    public async Task ListTags_returns_the_tags_of_the_repository()
    {
        var withTags = new RouteHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"name":"acme/plugin","tags":["1.0.0","1.1.0"]}""") });
        (await Client(withTags).ListTagsAsync("ghcr.io/acme/plugin:1.0.0", "t"))
            .Should().BeEquivalentTo("1.0.0", "1.1.0");
    }

    [Fact]
    public async Task ListTags_names_the_repository_the_registry_does_not_have()
    {
        var notFound = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var list = () => Client(notFound).ListTagsAsync("ghcr.io/acme/plugin:1.0.0", "t");

        (await list.Should().ThrowAsync<OciRepositoryNotFoundException>()).Which.Message.Should().Contain("'ghcr.io/acme/plugin'");
    }

    private const string Reference = "ghcr.io/acme/plugin:1.0.0";
    private const string ManifestDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static HttpResponseMessage HeadOk(string? digest)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK);
        if (digest is not null)
            resp.Headers.TryAddWithoutValidation("Docker-Content-Digest", digest);
        return resp;
    }

    [Fact]
    public async Task Resolves_the_manifest_digest_with_a_head_request_after_a_bearer_challenge()
    {
        var handler = new RouteHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/token"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"exchanged-token"}""") };
            if (req.Headers.Authorization?.Parameter != "exchanged-token")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    "Bearer realm=\"https://auth.example/token\",service=\"reg\",scope=\"repository:acme/plugin:pull\"");
                return resp;
            }
            return HeadOk(ManifestDigest);
        });

        var digest = await Client(handler).ResolveManifestDigestAsync(Reference, token: null);

        digest.Should().Be(ManifestDigest);
        handler.Requests.Where(r => r.RequestUri!.AbsolutePath.Contains("/manifests/")).Should().NotBeEmpty().And.OnlyContain(r => r.Method == HttpMethod.Head);
    }

    [Fact]
    public async Task Resolving_a_digest_yields_null_when_the_registry_reports_none()
    {
        var digest = await Client(new RouteHandler(_ => HeadOk(null))).ResolveManifestDigestAsync(Reference, "t");

        digest.Should().BeNull();
    }

    [Fact]
    public async Task Resolving_a_digest_yields_null_on_a_non_success_status()
    {
        var digest = await Client(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).ResolveManifestDigestAsync(Reference, "t");

        digest.Should().BeNull();
    }

    [Fact]
    public async Task Resolving_a_digest_yields_null_on_a_transport_failure_but_lets_cancellation_through()
    {
        var failing = new RouteHandler(_ => throw new HttpRequestException("connection reset"));
        (await Client(failing).ResolveManifestDigestAsync(Reference, "t")).Should().BeNull();

        using var cts = new CancellationTokenSource();
        var cancelling = new RouteHandler(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });
        var act = () => Client(cancelling).ResolveManifestDigestAsync(Reference, "t", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_bearer_token_response_that_is_not_json_leaves_the_challenge_unanswered()
    {
        var handler = new RouteHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/token"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not a token</html>") };
            var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            resp.Headers.TryAddWithoutValidation("WWW-Authenticate",
                "Bearer realm=\"https://auth.example/token\",service=\"reg\",scope=\"repository:acme/plugin:pull\"");
            return resp;
        });

        var digest = await Client(handler).ResolveManifestDigestAsync(Reference, token: null);

        digest.Should().BeNull();
        handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/manifests/")).Should().Be(1, "the request is not retried without a token");
    }
}

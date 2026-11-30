using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcSigningKeyRotationTests : IDisposable
{
    private const string Issuer = "https://idp.example.com/";
    private const string MetadataAddress = Issuer + ".well-known/openid-configuration";
    private const string ClientId = "reeve-client";

    private readonly RsaSecurityKey oldKey = NewKey("old");
    private readonly RsaSecurityKey newKey = NewKey("new");
    private readonly RsaSecurityKey neverPublished = NewKey("never-published");
    private readonly FakeProvider provider;
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private readonly ReadCountingClock clock = new(DateTimeOffset.UtcNow);
    private readonly OidcSigningKeyRefetchGate gate;

    public OidcSigningKeyRotationTests()
    {
        provider = new FakeProvider { Published = [oldKey], Signer = oldKey };
        gate = new OidcSigningKeyRefetchGate(clock);
    }

    public void Dispose() => cache.Dispose();

    [Fact]
    public async Task A_token_signed_by_a_key_the_provider_rotated_in_validates_after_one_refetch()
    {
        await RefreshAsync();
        provider.Published = [oldKey, newKey];
        provider.Signer = newKey;

        var refreshed = await RefreshAsync();

        refreshed.User.Subject.Should().Be("subject-123");
        provider.KeySetFetches.Should().Be(2);
    }

    [Fact]
    public async Task Unknown_keys_inside_the_window_refetch_once_and_then_fail_as_before()
    {
        await RefreshAsync();
        provider.Signer = neverPublished;

        await FluentActions.Awaiting(RefreshAsync).Should().ThrowAsync<InvalidOidcCallbackException>();
        await FluentActions.Awaiting(RefreshAsync).Should().ThrowAsync<InvalidOidcCallbackException>();
        await FluentActions.Awaiting(RefreshAsync).Should().ThrowAsync<InvalidOidcCallbackException>();

        provider.KeySetFetches.Should().Be(2);

        clock.Advance(OidcSigningKeyRefetchGate.Window);
        await FluentActions.Awaiting(RefreshAsync).Should().ThrowAsync<InvalidOidcCallbackException>();
        provider.KeySetFetches.Should().Be(3);
    }

    [Fact]
    public async Task A_burst_of_tokens_under_a_new_key_shares_one_refetch()
    {
        await RefreshAsync();
        provider.Published = [oldKey, newKey];
        provider.Signer = newKey;
        provider.HoldKeySet();
        var readsBefore = clock.Reads;

        var calls = Task.WhenAll(Enumerable.Range(0, 8).Select(_ => RefreshAsync()));
        await provider.KeySetEntered.WaitAsync(TimeSpan.FromSeconds(10));
        await Spin.UntilAsync(() => clock.Reads - readsBefore >= 8, because: "every caller reached the gate while the fetch was held");
        provider.ReleaseKeySet();
        var burst = await calls.WaitAsync(TimeSpan.FromSeconds(10));

        burst.Should().NotBeEmpty().And.AllSatisfy(result => result.User.Subject.Should().Be("subject-123"));
        provider.KeySetFetches.Should().Be(2);
    }

    [Fact]
    public async Task The_callers_of_one_refetch_do_not_share_one_callers_cancellation()
    {
        await RefreshAsync();
        provider.Published = [oldKey, newKey];
        provider.Signer = newKey;
        provider.HoldKeySet();
        using var abandoned = new CancellationTokenSource();
        var readsBefore = clock.Reads;

        var gaveUp = RefreshAsync(abandoned.Token);
        var waited = RefreshAsync();
        await provider.KeySetEntered.WaitAsync(TimeSpan.FromSeconds(10));
        await Spin.UntilAsync(() => clock.Reads - readsBefore >= 2, because: "both callers joined the refetch");
        await abandoned.CancelAsync();

        await FluentActions.Awaiting(() => gaveUp).Should().ThrowAsync<OperationCanceledException>();
        provider.ReleaseKeySet();
        (await waited.WaitAsync(TimeSpan.FromSeconds(10))).User.Subject.Should().Be("subject-123");
    }

    [Fact]
    public async Task A_caller_inside_the_window_after_a_successful_refetch_gets_the_refetched_keys()
    {
        using var peerCache = new MemoryCache(new MemoryCacheOptions());
        (await RefreshAsync(cache)).User.Subject.Should().Be("subject-123");
        (await RefreshAsync(peerCache)).User.Subject.Should().Be("subject-123");

        provider.Published = [oldKey, newKey];
        provider.Signer = newKey;
        var fetchesBeforeRotation = provider.KeySetFetches;

        (await RefreshAsync(cache)).User.Subject.Should().Be("subject-123");

        (await RefreshAsync(peerCache)).User.Subject.Should().Be("subject-123");

        provider.KeySetFetches.Should().Be(fetchesBeforeRotation + 1);
    }

    private Task<OidcExchangeResult> RefreshAsync() => RefreshAsync(cache, CancellationToken.None);

    private Task<OidcExchangeResult> RefreshAsync(IMemoryCache memoryCache) => RefreshAsync(memoryCache, CancellationToken.None);

    private Task<OidcExchangeResult> RefreshAsync(CancellationToken cancellationToken) => RefreshAsync(cache, cancellationToken);

    private async Task<OidcExchangeResult> RefreshAsync(IMemoryCache memoryCache, CancellationToken cancellationToken)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Authentication:Oidc:AllowPrivateMetadata"] = "true" })
            .Build();
        var client = new OidcBackchannelClient(
            new HttpClient(provider), memoryCache, configuration, NullLogger<OidcBackchannelClient>.Instance, gate);

        var request = new OidcRefreshRequest("Test IdP", Issuer, MetadataAddress, Issuer + "token", ClientId, "secret", "refresh-token");
        var answer = await client.RefreshTokensAsync(request, cancellationToken);
        return await client.ValidateRefreshAsync(request, answer, cancellationToken);
    }

    private sealed class ReadCountingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int reads;

        public int Reads => Volatile.Read(ref reads);

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref reads);
            return base.GetUtcNow();
        }
    }

    private static RsaSecurityKey NewKey(string keyId) => new(RSA.Create(2048)) { KeyId = keyId };

    private sealed class FakeProvider : HttpMessageHandler
    {
        private int keySetFetches;

        public IReadOnlyList<RsaSecurityKey> Published { get; set; } = [];

        public RsaSecurityKey Signer { get; set; } = null!;

        private TaskCompletionSource? keySetHold;
        private TaskCompletionSource keySetEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task KeySetEntered => keySetEntered.Task;

        public void HoldKeySet() => keySetHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseKeySet() => keySetHold?.TrySetResult();

        public int KeySetFetches => Volatile.Read(ref keySetFetches);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("openid-configuration", StringComparison.Ordinal))
            {
                return Json(new
                {
                    issuer = Issuer,
                    jwks_uri = Issuer + "jwks",
                    token_endpoint = Issuer + "token",
                    authorization_endpoint = Issuer + "authorize",
                });
            }

            if (path.EndsWith("jwks", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref keySetFetches);
                var published = Published;
                if (keySetHold is { } hold)
                {
                    keySetEntered.TrySetResult();
                    await hold.Task;
                }

                return Json(new { keys = published.Select(key => JsonWebKeyConverter.ConvertFromRSASecurityKey(PublicPart(key))).ToArray() });
            }

            return Json(new { id_token = IdToken(Signer), refresh_token = "rotated", expires_in = 300, token_type = "Bearer" });
        }

        private static RsaSecurityKey PublicPart(RsaSecurityKey key) =>
            new(key.Rsa.ExportParameters(includePrivateParameters: false)) { KeyId = key.KeyId };

        private static string IdToken(RsaSecurityKey signer) =>
            new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = ClientId,
                Expires = DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new SigningCredentials(signer, SecurityAlgorithms.RsaSha256),
                Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = "subject-123" },
            });

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
    }
}

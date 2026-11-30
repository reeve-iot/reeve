using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Secrets;
using System.Threading.Channels;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class StartupSecretReferenceResolverTests
{
    [Fact]
    public void Startup_reference_composition_builds_the_secret_resolver()
    {
        using var provider = ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(ProviderConfiguration());

        FluentActions.Invoking(() => provider.GetRequiredService<ISecretResolver>()).Should().NotThrow();
    }

    [Fact]
    public void Startup_reference_composition_resolves_a_vault_reference()
    {
        var tokenPath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tokenPath, "test-token");
            var configuration = new ConfigurationBuilder()
                .AddConfiguration(ProviderConfiguration(
                    ("Parameters:Address", "https://vault.test"),
                    ("Parameters:Auth:Token:File", tokenPath)))
                .Build();

            var resolved = ServiceCollectionExtensions.ResolveStartupSecretReferencesAsync(
                configuration,
                new Dictionary<string, string>
                {
                    ["Authentication:Jwt:SigningKey"] = "primary:home/app#jwt"
                },
                services => services.AddHttpClient("secret-provider:primary")
                    .ConfigurePrimaryHttpMessageHandler(() => new StartupVaultHandler()));

            resolved.Should().ContainKey("Authentication:Jwt:SigningKey")
                .WhoseValue.Should().Be("startup-jwt-signing-key-0123456789abcdef");
        }
        finally
        {
            File.Delete(tokenPath);
        }
    }

    [Fact]
    public void Startup_provider_registration_rejects_provider_parameter_references()
    {
        var configuration = ProviderConfiguration(("Parameters:Token_REF", "ref:other:home/token#value"));

        var exception = FluentActions.Invoking(() =>
                ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(configuration))
            .Should().Throw<InvalidOperationException>().Which;

        exception.Message.Should().Contain("Token_REF").And.Contain("cannot use _REF");
    }

    [Fact]
    public void Startup_provider_registration_loads_inline_pem_and_ca_file_path()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=vault.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pem = certificate.ExportCertificatePem();
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, pem);
            foreach (var caBundle in new[] { pem, path })
            {
                using var services = ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(
                    ProviderConfiguration(("Parameters:CaBundle", caBundle)));
                services.GetRequiredService<ISecretProviderRegistry>().Providers
                    .Should().ContainSingle(provider => provider.Id == "primary");
            }

            var badPem = "-----BEGIN CERTIFICATE-----\nnot-base64\n-----END CERTIFICATE-----";
            var exception = FluentActions.Invoking(() =>
                    ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(
                        ProviderConfiguration(("Parameters:CaBundle", badPem))))
                .Should().Throw<InvalidOperationException>().Which;
            exception.Message.Should().Contain("inline PEM content or a readable PEM file path");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IConfiguration ProviderConfiguration(params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["SecretProviders:0:Id"] = "primary",
            ["SecretProviders:0:Type"] = "vault",
            ["SecretProviders:0:Parameters:Address"] = "https://vault.test",
            ["SecretProviders:0:Parameters:KvMount"] = "secret",
            ["SecretProviders:0:Parameters:AllowedPrefixes:0"] = "home",
            ["SecretProviders:0:Parameters:Auth:Method"] = "token",
            ["SecretProviders:0:Parameters:Auth:Token:File"] = "/run/secrets/vault-token"
        };
        foreach (var (key, value) in extra)
            values[$"SecretProviders:0:{key}"] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private sealed class StartupVaultHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.GetValues("X-Vault-Token").Should().ContainSingle().Which.Should().Be("test-token");
            if (request.RequestUri!.AbsolutePath == "/v1/auth/token/lookup-self")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{\"ttl\":3600,\"renewable\":false}}")
                });
            }

            request.RequestUri!.AbsolutePath.Should().Be("/v1/secret/data/home/app");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"data\":{\"data\":{\"jwt\":\"startup-jwt-signing-key-0123456789abcdef\"},\"metadata\":{\"version\":1,\"destroyed\":false,\"deletion_time\":\"\"}}}")
            });
        }
    }

    [Fact]
    public async Task ResolveAsync_retries_provider_outage_and_returns_secret_by_setting()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        resolver.ResolveAsync("home:reeve/db#password", Arg.Any<CancellationToken>())
            .Returns(_ => throw new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline"),
                _ => Task.FromResult(new SecretValue("resolved")));
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, clock);

        var pending = sut.ResolveAsync(
            new Dictionary<string, string> { ["Database:Password"] = "home:reeve/db#password" },
            TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await pending;

        result["Database:Password"].Should().Be("resolved");
        await resolver.Received(2).ResolveAsync("home:reeve/db#password", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_fails_forbidden_provider_without_retry()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        resolver.ResolveAsync("home:reeve/db#password", Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new SecretProviderException(SecretProviderFailureKind.Forbidden, "denied"));
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, clock);

        var act = () => sut.ResolveAsync(
            new Dictionary<string, string> { ["Database:Password"] = "home:reeve/db#password" },
            TimeSpan.FromSeconds(5));

        var error = await act.Should().ThrowAsync<InvalidOperationException>();
        error.Which.Message.Should().Contain("Database:Password").And.Contain("home").And.Contain("Forbidden");
        await resolver.Received(1).ResolveAsync("home:reeve/db#password", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_stops_after_the_shared_deadline()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ =>
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                throw new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline");
            });
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, clock);

        var action = () => sut.ResolveAsync(new Dictionary<string, string> { ["Database:Password_REF"] = "home:reeve/db#password" }, TimeSpan.FromSeconds(1));

        var error = await action.Should().ThrowAsync<InvalidOperationException>();
        error.Which.Message.Should().Contain("Database:Password").And.Contain("Unavailable");
        await resolver.Received(1).ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_caps_the_final_retry_delay_at_the_shared_deadline()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        var timeProvider = new TrackingTimeProvider(clock);
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline"));
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, timeProvider);
        using var cancellation = new CancellationTokenSource();
        var pending = sut.ResolveAsync(new Dictionary<string, string> { ["Database:Password_REF"] = "home:reeve/db#password" },
            TimeSpan.FromMilliseconds(2500), cancellation.Token);

        try
        {
            var firstDelay = await timeProvider.RetryDelays.ReadAsync();
            firstDelay.Should().Be(TimeSpan.FromSeconds(1));
            clock.Advance(firstDelay);
            var finalDelay = await timeProvider.RetryDelays.ReadAsync();
            finalDelay.Should().Be(TimeSpan.FromMilliseconds(1500));
            clock.Advance(finalDelay);
            var action = () => pending;
            (await action.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("remained unavailable");
        }
        finally
        {
            cancellation.Cancel();
            clock.Advance(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ResolveAsync_retries_non_tls_http_request_failures()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "dns unavailable"),
                _ => Task.FromResult(new SecretValue("resolved")));
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, clock);
        var pending = sut.ResolveAsync(new Dictionary<string, string> { ["Database:Password"] = "home:reeve/db#password" },
            TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(1));
        (await pending)["Database:Password"].Should().Be("resolved");
        await resolver.Received(2).ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_does_not_retry_tls_failures_wrapped_as_provider_unavailable()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new SecretProviderException(SecretProviderFailureKind.Unavailable,
                "TLS failed", new HttpRequestException(HttpRequestError.SecureConnectionError, "certificate rejected")));
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, clock);
        using var cancellation = new CancellationTokenSource();
        var pending = sut.ResolveAsync(new Dictionary<string, string> { ["Database:Password"] = "home:reeve/db#password" },
            TimeSpan.FromSeconds(5), cancellation.Token);

        try
        {
            pending.IsCompleted.Should().BeTrue("a TLS failure wrapped by the provider is permanent");
            Func<Task> action = () => pending;
            (await action.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Unavailable");
            await resolver.Received(1).ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            cancellation.Cancel();
            clock.Advance(TimeSpan.FromSeconds(5));
            try { await pending; } catch (InvalidOperationException) { }
        }
    }

    [Fact]
    public async Task ResolveAsync_uses_increasing_retry_intervals()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        var timeProvider = new TrackingTimeProvider(clock);
        var outcomes = new Queue<Func<Task<SecretValue>>>([
            () => Task.FromException<SecretValue>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline")),
            () => Task.FromException<SecretValue>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline")),
            () => Task.FromException<SecretValue>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline")),
            () => Task.FromException<SecretValue>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline")),
            () => Task.FromResult(new SecretValue("resolved"))
        ]);
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => outcomes.Dequeue()());
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, timeProvider);
        using var cancellation = new CancellationTokenSource();
        var pending = sut.ResolveAsync(new Dictionary<string, string> { ["Database:Password"] = "home:reeve/db#password" },
            TimeSpan.FromSeconds(60), cancellation.Token);

        try
        {
            foreach (var expected in new[] { 1, 2, 4, 8 }.Select(seconds => TimeSpan.FromSeconds(seconds)))
            {
                var actual = await timeProvider.RetryDelays.ReadAsync();
                actual.Should().Be(expected);
                clock.Advance(actual);
            }
            (await pending)["Database:Password"].Should().Be("resolved");
        }
        finally
        {
            cancellation.Cancel();
            clock.Advance(TimeSpan.FromSeconds(60));
        }
    }

    [Fact]
    public void Startup_secret_logging_provider_emits_warning_levels()
    {
        using var provider = ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(new ConfigurationBuilder().Build());

        provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<StartupSecretReferenceResolver>>()
            .IsEnabled(LogLevel.Warning).Should().BeTrue();
    }

    [Fact]
    public async Task ResolveAsync_fails_tls_errors_without_retry()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "certificate rejected"));
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, clock);

        var action = () => sut.ResolveAsync(new Dictionary<string, string> { ["Authentication:Jwt:SigningKey"] = "home:reeve/jwt#key" }, TimeSpan.FromSeconds(2));

        (await action.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("HttpRequestException");
        await resolver.Received(1).ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_fails_for_an_empty_provider_value_without_retry()
    {
        var resolver = Substitute.For<ISecretResolver>();
        var clock = new FakeTimeProvider();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new SecretValue(" \n"));
        var sut = new StartupSecretReferenceResolver(resolver, NullLogger<StartupSecretReferenceResolver>.Instance, clock);

        var action = () => sut.ResolveAsync(new Dictionary<string, string> { ["BootstrapAdmin:InitialPassword"] = "home:reeve/bootstrap#password" }, TimeSpan.FromSeconds(2));

        (await action.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("empty value");
        await resolver.Received(1).ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private sealed class TrackingTimeProvider(FakeTimeProvider clock) : TimeProvider
    {
        private readonly Channel<TimeSpan> retryDelays = Channel.CreateUnbounded<TimeSpan>();

        public ChannelReader<TimeSpan> RetryDelays => retryDelays.Reader;
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        public override long GetTimestamp() => clock.GetTimestamp();
        public override long TimestampFrequency => clock.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            retryDelays.Writer.TryWrite(dueTime);
            return clock.CreateTimer(callback, state, dueTime, period);
        }
    }
}

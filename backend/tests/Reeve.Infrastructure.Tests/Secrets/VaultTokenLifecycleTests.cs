using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class VaultTokenLifecycleTests
{
    [Fact]
    public void Ca_bundle_accepts_inline_pem_and_a_file_path()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=vault.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pem = certificate.ExportCertificatePem();
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, pem);

            VaultCertificateValidation.LoadBundleOrPath(pem).Should().ContainSingle();
            VaultCertificateValidation.LoadBundleOrPath(path).Should().ContainSingle();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Invalid_ca_bundle_is_rejected_with_a_clear_error()
    {
        foreach (var value in new[]
        {
            "not a PEM or readable path",
            "-----BEGIN CERTIFICATE-----\nnot-base64\n-----END CERTIFICATE-----"
        })
        {
            var exception = FluentActions.Invoking(() => VaultCertificateValidation.LoadBundleOrPath(value))
                .Should().Throw<InvalidOperationException>().Which;
            exception.Message.Should().Contain("inline PEM content or a readable PEM file path");
        }
    }

    [Fact]
    public async Task Token_is_not_renewed_before_due_and_renews_before_expiry()
    {
        var paths = new ConcurrentQueue<string>();
        var handler = Handler((request, _) =>
        {
            paths.Enqueue(request.RequestUri!.AbsolutePath);
            return Auth("lease-token", 10, true);
        });
        var clock = new FakeTimeProvider();
        var session = Session(handler, AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromMilliseconds(7900));
        await session.MaintainAsync(default);
        paths.Should().ContainSingle(path => path.EndsWith("/login", StringComparison.Ordinal));
        paths.Should().NotContain(path => path.EndsWith("/renew-self", StringComparison.Ordinal));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await session.MaintainAsync(default);
        paths.Should().Contain(path => path.EndsWith("/renew-self", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refused_renewal_with_dead_token_relogs_and_read_succeeds()
    {
        var clock = new FakeTimeProvider();
        var logins = 0;
        var handler = Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Auth($"token-{Interlocked.Increment(ref logins)}", 10, true);
            if (path.EndsWith("/renew-self", StringComparison.Ordinal)) return Response(HttpStatusCode.Forbidden);
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return Response(HttpStatusCode.Forbidden);
            return ReadResponse(request);
        });
        var provider = Provider(handler, AppRole(), clock);
        await provider.ReadAsync("home/db", "password");
        clock.Advance(TimeSpan.FromSeconds(8));

        var result = await provider.ReadAsync("home/db", "password");

        result.Value.Should().Be("ok");
        logins.Should().Be(2);
    }

    [Fact]
    public async Task Failed_relogin_keeps_the_still_valid_token()
    {
        var clock = new FakeTimeProvider();
        var logins = 0;
        var dataTokens = new ConcurrentQueue<string>();
        var handler = Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal))
                return Interlocked.Increment(ref logins) == 1 ? Auth("live-token", 10, true) : Response(HttpStatusCode.ServiceUnavailable);
            if (path.EndsWith("/renew-self", StringComparison.Ordinal)) return Response(HttpStatusCode.BadRequest);
            dataTokens.Enqueue(request.Headers.GetValues("X-Vault-Token").Single());
            return ReadResponse(request);
        });
        var provider = Provider(handler, AppRole(), clock);
        await provider.ReadAsync("home/db", "password");
        clock.Advance(TimeSpan.FromSeconds(8));

        (await provider.ReadAsync("home/db", "password")).Value.Should().Be("ok");

        logins.Should().Be(2);
        dataTokens.Should().NotBeEmpty().And.OnlyContain(value => value == "live-token");
    }

    [Fact]
    public async Task Many_parallel_reads_share_one_relogin_after_refused_renewal()
    {
        var clock = new FakeTimeProvider();
        var logins = 0;
        var missingTokenRequests = 0;
        var renewEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRenew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Handler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Auth($"token-{Interlocked.Increment(ref logins)}", 10, true);
            if (path.EndsWith("/renew-self", StringComparison.Ordinal))
            {
                renewEntered.TrySetResult();
                await releaseRenew.Task;
                return Response(HttpStatusCode.Forbidden);
            }
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return Response(HttpStatusCode.Forbidden);
            if (!request.Headers.Contains("X-Vault-Token")) Interlocked.Increment(ref missingTokenRequests);
            return ReadResponse(request);
        });
        var provider = Provider(handler, AppRole(), clock);
        await provider.ReadAsync("home/db", "password");
        clock.Advance(TimeSpan.FromSeconds(8));

        var callersStarted = 0;
        var allCallersStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = Enumerable.Range(0, 24).Select(async _ =>
        {
            if (Interlocked.Increment(ref callersStarted) == 24) allCallersStarted.TrySetResult();
            return await provider.ReadAsync("home/db", "password");
        }).ToArray();
        await renewEntered.Task;
        await allCallersStarted.Task;
        releaseRenew.TrySetResult();
        var results = await Task.WhenAll(reads);

        results.Should().NotBeEmpty().And.OnlyContain(value => value.Value == "ok");
        logins.Should().Be(2);
        missingTokenRequests.Should().Be(0);
    }

    [Fact]
    public async Task A_read_forbidden_relogs_once_and_retries_once()
    {
        var logins = 0;
        var oldReads = 0;
        var handler = Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Auth($"token-{Interlocked.Increment(ref logins)}", 3600, true);
            var token = request.Headers.GetValues("X-Vault-Token").Single();
            if (path.Contains("/data/", StringComparison.Ordinal) && token == "token-1" && Interlocked.Increment(ref oldReads) == 1)
                return Response(HttpStatusCode.Forbidden);
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return Response(HttpStatusCode.Forbidden);
            return ReadResponse(request);
        });
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        var result = await provider.ReadAsync("home/db", "password");

        result.Value.Should().Be("ok");
        logins.Should().Be(2);
        oldReads.Should().Be(1);
    }

    [Fact]
    public async Task A_live_token_policy_denial_stays_forbidden_and_keeps_the_token()
    {
        var logins = 0;
        var usedTokens = new ConcurrentQueue<string>();
        var handler = Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Auth($"token-{Interlocked.Increment(ref logins)}", 3600, true);
            var used = request.Headers.GetValues("X-Vault-Token").Single();
            usedTokens.Enqueue(used);
            if (path.Contains("/private", StringComparison.Ordinal)) return Response(HttpStatusCode.Forbidden);
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}");
            return ReadResponse(request);
        });
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        var denied = await FluentActions.Invoking(() => provider.ReadAsync("home/private", "password"))
            .Should().ThrowAsync<SecretProviderException>();
        denied.Which.Kind.Should().Be(SecretProviderFailureKind.Forbidden);
        (await provider.ReadAsync("home/db", "password")).Value.Should().Be("ok");

        logins.Should().Be(1);
        usedTokens.Should().NotBeEmpty().And.OnlyContain(value => value == "token-1");
    }

    [Fact]
    public async Task Concurrent_refusals_of_a_dead_token_share_one_reauthentication()
    {
        var logins = 0;
        var oldReads = 0;
        var concurrentBatch = 0;
        var allRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Handler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Auth($"token-{Interlocked.Increment(ref logins)}", 3600, true);
            var current = request.Headers.GetValues("X-Vault-Token").Single();
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return current == "token-1"
                ? Response(HttpStatusCode.Forbidden) : Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}");
            if (current == "token-1" && Volatile.Read(ref concurrentBatch) == 1)
            {
                if (Interlocked.Increment(ref oldReads) == 12) allRejected.TrySetResult();
                await releaseReads.Task;
                return Response(HttpStatusCode.Forbidden);
            }
            return ReadResponse(request);
        });
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());
        await provider.ReadAsync("home/db", "password");
        Volatile.Write(ref concurrentBatch, 1);

        var pendingReads = Enumerable.Range(0, 12).Select(_ => provider.ReadAsync("home/db", "password")).ToArray();
        await allRejected.Task;
        releaseReads.TrySetResult();
        var reads = await Task.WhenAll(pendingReads);

        reads.Should().NotBeEmpty().And.OnlyContain(value => value.Value == "ok");
        logins.Should().Be(2);
    }

    [Fact]
    public async Task Token_file_change_is_looked_up_to_learn_lease_and_renewal()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "token-one");
            var tokens = new ConcurrentQueue<string>();
            var handler = Handler((request, _) =>
            {
                tokens.Enqueue(request.Headers.GetValues("X-Vault-Token").Single());
                if (request.RequestUri!.AbsolutePath.EndsWith("/renew-self", StringComparison.Ordinal)) return Auth("token-one", 20, true);
                return Json("{\"data\":{\"ttl\":20,\"renewable\":true}}");
            });
            var clock = new FakeTimeProvider();
            var session = Session(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, clock);
            (await session.GetTokenAsync(default)).Should().Be("token-one");
            clock.Advance(TimeSpan.FromSeconds(16));
            await session.MaintainAsync(default);
            await File.WriteAllTextAsync(file, "token-two\n");
            (await session.GetTokenAsync(default)).Should().Be("token-two");
            tokens.Should().ContainInOrder("token-one", "token-one", "token-two");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Zero_lease_does_not_cause_a_login_or_renewal_loop()
    {
        var calls = new ConcurrentQueue<string>();
        var handler = Handler((request, _) =>
        {
            calls.Enqueue(request.RequestUri!.AbsolutePath);
            return Auth("periodic-token", 0, true);
        });
        var clock = new FakeTimeProvider();
        var session = Session(handler, AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromDays(5));
        await session.MaintainAsync(default);
        calls.Should().ContainSingle(path => path.EndsWith("/login", StringComparison.Ordinal));
        calls.Should().NotContain(path => path.EndsWith("/renew-self", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Expired_token_is_never_sent_when_renewal_keeps_failing()
    {
        var clock = new FakeTimeProvider();
        var sentExpiredToken = false;
        var handler = Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Auth("short-token", 10, true);
            if (path.EndsWith("/renew-self", StringComparison.Ordinal)) return Response(HttpStatusCode.ServiceUnavailable);
            if (path.Contains("/data/", StringComparison.Ordinal)) return ReadResponse(request);
            if (request.Headers.GetValues("X-Vault-Token").Single() == "short-token" && clock.GetUtcNow() >= DateTimeOffset.UnixEpoch.AddSeconds(10))
                sentExpiredToken = true;
            return ReadResponse(request);
        });
        var provider = Provider(handler, AppRole(), clock);
        await provider.ReadAsync("home/db", "password");
        clock.Advance(TimeSpan.FromSeconds(8));
        await provider.ReadAsync("home/db", "password");
        clock.Advance(TimeSpan.FromSeconds(3));

        var error = await FluentActions.Invoking(() => provider.ReadAsync("home/db", "password"))
            .Should().ThrowAsync<SecretProviderException>();

        error.Which.Kind.Should().Be(SecretProviderFailureKind.Unavailable);
        sentExpiredToken.Should().BeFalse();
    }

    [Fact]
    public async Task Empty_token_file_during_rewrite_keeps_the_last_validated_token()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "sink-token");
            var requests = new ConcurrentQueue<string>();
            var handler = Handler((request, _) =>
            {
                requests.Enqueue(request.Headers.GetValues("X-Vault-Token").Single());
                return request.RequestUri!.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal)
                    ? Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}") : ReadResponse(request);
            });
            var provider = Provider(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, new FakeTimeProvider());
            (await provider.ReadAsync("home/db", "password")).Value.Should().Be("ok");
            await File.WriteAllTextAsync(file, "");

            (await provider.ReadAsync("home/db", "password")).Value.Should().Be("ok");
            requests.Should().NotBeEmpty().And.OnlyContain(value => value == "sink-token");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Token_file_lookup_failure_never_sends_the_unvalidated_replacement()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "old-token");
            var used = new ConcurrentQueue<string>();
            var handler = Handler((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                var token = request.Headers.GetValues("X-Vault-Token").Single();
                if (path.Contains("/data/", StringComparison.Ordinal)) used.Enqueue(token);
                if (path.EndsWith("lookup-self", StringComparison.Ordinal))
                    return token == "new-token" ? Response(HttpStatusCode.ServiceUnavailable) : Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}");
                return ReadResponse(request);
            });
            var provider = Provider(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, new FakeTimeProvider());
            (await provider.ReadAsync("home/db", "password")).Value.Should().Be("ok");
            await File.WriteAllTextAsync(file, "new-token");

            (await provider.ReadAsync("home/db", "password")).Value.Should().Be("ok");
            used.Should().Contain("old-token").And.NotContain("new-token");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Renewal_bad_request_marks_token_nonrenewable_and_logs_in_again()
    {
        var clock = new FakeTimeProvider();
        var logins = 0;
        var handler = Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Auth($"token-{Interlocked.Increment(ref logins)}", 10, true);
            if (path.EndsWith("/renew-self", StringComparison.Ordinal)) return Response(HttpStatusCode.BadRequest);
            return ReadResponse(request);
        });
        var session = Session(handler, AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromSeconds(8));

        await session.MaintainAsync(default);

        logins.Should().Be(2);
        (await session.GetTokenAsync(default)).Should().Be("token-2");
    }

    [Fact]
    public async Task Nonrenewable_lease_reauthenticates_before_expiry_without_a_renew_request()
    {
        var clock = new FakeTimeProvider();
        var requests = new ConcurrentQueue<string>();
        var handler = Handler((request, _) =>
        {
            requests.Enqueue(request.RequestUri!.AbsolutePath);
            return Auth("static-lease-token", 10, false);
        });
        var session = Session(handler, AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromSeconds(8));

        await session.MaintainAsync(default);

        requests.Count(path => path.EndsWith("/login", StringComparison.Ordinal)).Should().Be(2);
        requests.Should().NotContain(path => path.EndsWith("/renew-self", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Transient_renewal_failure_keeps_the_unexpired_token_and_records_failure()
    {
        var clock = new FakeTimeProvider();
        var renewals = 0;
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("live-token", 10, true)
            : Interlocked.Increment(ref renewals) > 0 ? Response(HttpStatusCode.ServiceUnavailable, "standby restart") : Auth("live-token", 10, true));
        var session = Session(handler, AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromSeconds(8));

        (await session.GetTokenAsync(default)).Should().Be("live-token");
        await session.MaintainAsync(default);

        session.LastAuthFailure.Should().Contain("503");
        renewals.Should().Be(1);
    }

    [Fact]
    public async Task Renewal_timeout_keeps_the_unexpired_token_and_is_shared_with_waiting_reads()
    {
        var clock = new FakeTimeProvider();
        var renewals = 0;
        var handler = Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)) return Task.FromResult(Auth("live-token", 10, true));
            Interlocked.Increment(ref renewals);
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("timed out"));
        });
        var session = Session(handler, AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromSeconds(8));

        (await session.GetTokenAsync(default)).Should().Be("live-token");
        await session.MaintainAsync(default);

        renewals.Should().Be(1);
        session.LastAuthFailure.Should().Contain("timed out");
    }

    [Fact]
    public async Task Refused_token_file_renewal_waits_for_a_changed_file_without_retrying_each_tick()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "sink-token");
            var clock = new FakeTimeProvider();
            var renewals = 0;
            var lookups = 0;
            var handler = Handler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal))
                    return Interlocked.Increment(ref lookups) == 1
                        ? Json("{\"data\":{\"ttl\":10,\"renewable\":true}}") : Response(HttpStatusCode.Forbidden);
                Interlocked.Increment(ref renewals);
                return Response(HttpStatusCode.Forbidden);
            });
            var session = Session(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, clock);
            await session.GetTokenAsync(default);
            clock.Advance(TimeSpan.FromSeconds(8));

            await session.MaintainAsync(default);
            await session.MaintainAsync(default);

            renewals.Should().Be(1);
            session.LastAuthFailure.Should().Contain("waiting to retry");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Dead_token_file_value_is_retried_after_the_cooldown_without_a_file_change()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "sink-token");
            var clock = new FakeTimeProvider();
            var lookups = 0;
            var dead = false;
            var handler = Handler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal))
                    return Interlocked.Increment(ref lookups) == 2
                        ? Response(HttpStatusCode.Forbidden) : Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}");
                return dead ? Response(HttpStatusCode.Forbidden) : ReadResponse(request);
            });
            var session = Session(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, clock);
            await session.GetTokenAsync(default);
            dead = true;
            await FluentActions.Invoking(() => session.SendAsync(HttpMethod.Get, "v1/secret/data/x", default)).Should().ThrowAsync<SecretProviderException>();
            await FluentActions.Invoking(() => session.SendAsync(HttpMethod.Get, "v1/secret/data/x", default)).Should().ThrowAsync<SecretProviderException>();
            lookups.Should().Be(2);
            dead = false;
            clock.Advance(TimeSpan.FromSeconds(16));

            using var response = await session.SendAsync(HttpMethod.Get, "v1/secret/data/x", default);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            lookups.Should().Be(3);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Refused_new_token_file_value_is_retried_after_the_cooldown_and_counts_a_bad_request_as_refusal()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "token-one");
            var clock = new FakeTimeProvider();
            var badLookups = 0;
            var handler = Handler((request, _) =>
            {
                var presented = request.Headers.GetValues("X-Vault-Token").Single();
                if (presented == "token-two" && Interlocked.Increment(ref badLookups) == 1) return Response(HttpStatusCode.BadRequest);
                return Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}");
            });
            var session = Session(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, clock);
            await session.GetTokenAsync(default);
            await File.WriteAllTextAsync(file, "token-two");

            (await session.GetTokenAsync(default)).Should().Be("token-one");
            (await session.GetTokenAsync(default)).Should().Be("token-one");
            badLookups.Should().Be(1);
            clock.Advance(TimeSpan.FromSeconds(16));

            (await session.GetTokenAsync(default)).Should().Be("token-two");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Extended_lease_seen_by_lookup_keeps_a_token_whose_renewal_is_denied()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "sink-token");
            var clock = new FakeTimeProvider();
            var lookups = 0;
            var handler = Handler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal))
                    return Json(Interlocked.Increment(ref lookups) == 1
                        ? "{\"data\":{\"ttl\":10,\"renewable\":true}}" : "{\"data\":{\"ttl\":100,\"renewable\":true}}");
                return Response(HttpStatusCode.Forbidden);
            });
            var session = Session(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, clock);
            await session.GetTokenAsync(default);
            clock.Advance(TimeSpan.FromSeconds(8));
            await session.GetTokenAsync(default);
            clock.Advance(TimeSpan.FromSeconds(5));

            (await session.GetTokenAsync(default)).Should().Be("sink-token");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Initial_login_refusal_is_typed_and_does_not_create_an_empty_token()
    {
        var session = Session(Handler((_, _) => Response(HttpStatusCode.Forbidden)), AppRole(), new FakeTimeProvider());
        var act = () => session.GetTokenAsync(default);

        var error = await act.Should().ThrowAsync<SecretProviderException>();

        error.Which.Kind.Should().Be(SecretProviderFailureKind.Forbidden);
    }

    [Fact]
    public async Task Kubernetes_login_and_renewal_send_namespace_and_projected_audience_is_not_a_body_field()
    {
        var tokenPath = Path.GetTempFileName();
        try
        {
            var projectedJwt = ProjectedJwt("vault");
            await File.WriteAllTextAsync(tokenPath, projectedJwt);
            var requests = new ConcurrentQueue<(string Path, string? Namespace, string? Body)>();
            var handler = Handler(async (request, _) =>
            {
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                requests.Enqueue((request.RequestUri!.AbsolutePath, request.Headers.GetValues("X-Vault-Namespace").SingleOrDefault(), body));
                return Auth("kube-token", 10, true);
            });
            var auth = new VaultAuthenticationOptions
            {
                Method = "kubernetes",
                Kubernetes = new VaultKubernetesAuthOptions { Role = "reeve", Audience = "vault", ServiceAccountTokenFile = tokenPath }
            };
            var clock = new FakeTimeProvider();
            var session = Session(handler, auth, clock, "team-a");
            await session.GetTokenAsync(default);
            clock.Advance(TimeSpan.FromSeconds(8));
            await session.MaintainAsync(default);

            requests.Should().NotBeEmpty().And.OnlyContain(request => request.Namespace == "team-a");
            requests.First().Body.Should().Contain(projectedJwt).And.NotContain("audience");
            requests.Last().Path.Should().EndWith("/renew-self");
        }
        finally { File.Delete(tokenPath); }
    }

    [Fact]
    public async Task Two_vault_compatible_providers_resolve_independently_with_distinct_namespaces_and_auth()
    {
        var tokenFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenFile, ProjectedJwt("vault"));
        try
        {
        var handlerA = Handler((request, _) =>
        {
            request.Headers.GetValues("X-Vault-Namespace").Single().Should().Be("openbao-ns");
            return request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
                ? Auth("bao-token", 3600, true) : ReadResponse(request);
        });
        var handlerB = Handler((request, _) =>
        {
            request.Headers.GetValues("X-Vault-Namespace").Single().Should().Be("vault-ns");
            return request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
                ? Auth("vault-token", 3600, true) : ReadResponse(request);
        });
        var bao = Provider(handlerA, AppRole(), new FakeTimeProvider(), id: "home-bao", namespaceName: "openbao-ns");
        var vaultAuth = new VaultAuthenticationOptions
        {
            Method = "kubernetes",
            Kubernetes = new VaultKubernetesAuthOptions { Role = "reeve", Audience = "vault", ServiceAccountTokenFile = tokenFile }
        };
        var vault = Provider(handlerB, vaultAuth, new FakeTimeProvider(), id: "lab-vault", namespaceName: "vault-ns");
        var registry = new SecretProviderRegistry([bao, vault]);

        registry.TryGet("home-bao", out var first).Should().BeTrue();
        registry.TryGet("lab-vault", out var second).Should().BeTrue();
        (await first.ReadAsync("home/db", "password")).Value.Should().Be("ok");
        (await second.ReadAsync("home/db", "password")).Value.Should().Be("ok");
        }
        finally { File.Delete(tokenFile); }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.NoContent, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task Health_requires_authenticated_successful_vault_health(HttpStatusCode status, bool expected)
    {
        var handler = Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)) return Auth("health-token", 3600, true);
            if (request.RequestUri.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal))
                return Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}");
            request.RequestUri.Query.Should().Contain("standbyok=true").And.Contain("perfstandbyok=true");
            request.Headers.GetValues("X-Vault-Token").Single().Should().Be("health-token");
            return Response(status, "sealed or unavailable");
        });
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        (await provider.CheckHealthAsync()).Should().Be(expected);
        if (!expected) provider.HealthFailure.Should().Contain("HTTP");
    }

    [Fact]
    public async Task Provider_health_entry_names_the_provider_and_failure_reason()
    {
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("health-token", 3600, true) : Response(HttpStatusCode.ServiceUnavailable));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider(), id: "lab-vault");
        var check = new SecretProviderHealthCheck(provider, new SecretProviderHealthSnapshot(), TimeProvider.System);
        var context = new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("secret-provider-lab-vault", _ => check, HealthStatus.Degraded, ["degraded"], null)
        };

        var result = await check.CheckHealthAsync(context);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("lab-vault").And.Contain("503");
    }

    [Fact]
    public async Task Health_revalidates_cached_token_and_reports_revocation()
    {
        var clock = new FakeTimeProvider();
        var revokedAt = clock.GetUtcNow().AddSeconds(31);
        var handler = Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
                return clock.GetUtcNow() < revokedAt ? Auth("health-token", 3600, true) : Response(HttpStatusCode.Forbidden);
            if (request.RequestUri.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal))
                return clock.GetUtcNow() < revokedAt
                    ? Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}") : Response(HttpStatusCode.Forbidden);
            return Response(HttpStatusCode.OK);
        });
        var provider = Provider(handler, AppRole(), clock);

        (await provider.CheckHealthAsync()).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(31));

        (await provider.CheckHealthAsync()).Should().BeFalse();
        provider.HealthFailure.Should().Contain("refused");
    }

    [Fact]
    public async Task Resolution_checks_allowed_prefix_and_reports_unknown_provider_as_a_typed_failure()
    {
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("read-token", 3600, true)
            : Json("{\"data\":{\"data\":{\"password\":\"ok\"},\"metadata\":{\"version\":1,\"destroyed\":false,\"deletion_time\":\"\"}}}"));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());
        var resolver = new SecretResolver(new SecretProviderRegistry([provider]));
        (await resolver.ResolveAsync("test-vault:home/db#password@1")).Value.Should().Be("ok");
        var denied = await FluentActions.Invoking(() => resolver.ResolveAsync("test-vault:private/db#password")).Should().ThrowAsync<SecretProviderException>();
        denied.Which.Kind.Should().Be(SecretProviderFailureKind.Forbidden);
        var missing = await FluentActions.Invoking(() => resolver.ResolveAsync("gone:home/db#password")).Should().ThrowAsync<SecretProviderException>();
        missing.Which.Kind.Should().Be(SecretProviderFailureKind.UnknownProvider);
    }

    [Fact]
    public async Task Vault_resolution_and_both_resolvers_preserve_the_secret_verbatim_for_its_consumer()
    {
        const string value = "  secret-value\r\n";
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("verbatim-token", 3600, true)
            : Json("{\"data\":{\"data\":{\"password\":\"  secret-value\\r\\n\"},\"metadata\":{\"version\":1,\"destroyed\":false,\"deletion_time\":\"\"}}}"));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());
        var resolver = new SecretResolver(new SecretProviderRegistry([provider]));
        var cachedResolver = new CachedSecretResolver(resolver, new KnownSecretRegistry(), new NullSecretResolutionFailureAuditor());

        var settings = await SecretReferenceMerge.ResolveAsync(
            new Dictionary<string, string> { ["Password"] = "ref:test-vault:home/db#password" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Password" },
            async (reference, cancellationToken) =>
                (await cachedResolver.ResolveAsync(reference, cancellationToken)).Value);

        settings["Password"].Should().Be(value);
    }

    [Fact]
    public async Task Resolver_refuses_a_path_outside_the_provider_prefixes_before_the_provider_is_called()
    {
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("stub");
        provider.AllowedPrefixes.Returns(["home"]);
        var resolver = new SecretResolver(new SecretProviderRegistry([provider]));

        var denied = await FluentActions.Invoking(() => resolver.ResolveAsync("stub:home-admin/db#password")).Should().ThrowAsync<SecretProviderException>();

        denied.Which.Kind.Should().Be(SecretProviderFailureKind.Forbidden);
        await provider.DidNotReceiveWithAnyArgs().ReadAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task Provider_enforces_prefixes_at_path_segment_boundaries()
    {
        var calls = 0;
        var handler = Handler((request, _) =>
        {
            Interlocked.Increment(ref calls);
            return request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
                ? Auth("prefix-token", 3600, true) : ReadResponse(request);
        });
        var provider = new VaultSecretProvider(new VaultProviderOptions
        {
            Id = "test-vault", Address = "https://vault.test", KvMount = "secret", AllowedPrefixes = ["home"]
        }, new HttpClient(handler), new FakeTimeProvider());

        var denied = await FluentActions.Invoking(() => provider.ReadAsync("home-admin/db", "password"))
            .Should().ThrowAsync<SecretProviderException>();

        denied.Which.Kind.Should().Be(SecretProviderFailureKind.Forbidden);
        calls.Should().Be(0);
    }

    [Fact]
    public async Task Destroyed_pinned_version_has_its_own_failure_kind()
    {
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("destroy-token", 3600, true) : Response(HttpStatusCode.NotFound, DeletedVersionBody(destroyed: true), "application/json"));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        var error = await FluentActions.Invoking(() => provider.ReadAsync("home/db", "password", "2"))
            .Should().ThrowAsync<SecretProviderException>();

        error.Which.Kind.Should().Be(SecretProviderFailureKind.Destroyed);
    }

    [Fact]
    public async Task Soft_deleted_pinned_version_is_not_found_rather_than_destroyed()
    {
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("soft-token", 3600, true) : Response(HttpStatusCode.NotFound, DeletedVersionBody(destroyed: false), "application/json"));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        var error = await FluentActions.Invoking(() => provider.ReadAsync("home/db", "password", "2"))
            .Should().ThrowAsync<SecretProviderException>();

        error.Which.Kind.Should().Be(SecretProviderFailureKind.NotFound);
    }

    private static string DeletedVersionBody(bool destroyed) =>
        "{\"data\":{\"data\":null,\"metadata\":{\"created_time\":\"2026-01-01T00:00:00Z\",\"deletion_time\":\"2026-01-02T00:00:00Z\",\"destroyed\":" +
        destroyed.ToString().ToLowerInvariant() + ",\"version\":2}}}";

    [Fact]
    public void Parser_keeps_at_inside_key_and_rejects_non_numeric_version_suffix()
    {
        SecretReferenceParser.Parse("test-vault:home/db#user@domain").Key.Should().Be("user@domain");
        SecretReferenceParser.Parse("test-vault:home/db#password@12").Version.Should().Be("12");
        var error = FluentActions.Invoking(() => SecretReferenceParser.Parse("test-vault:home/db#password@v2"))
            .Should().Throw<SecretProviderException>();
        error.Which.Kind.Should().Be(SecretProviderFailureKind.InvalidReference);
        FluentActions.Invoking(() => SecretReferenceParser.Parse("test-vault:home#db#password"))
            .Should().Throw<SecretProviderException>();
        FluentActions.Invoking(() => SecretReferenceParser.Parse("test-vault:home/db#password@"))
            .Should().Throw<SecretProviderException>();
        SecretReferenceParser.Parse("test-vault:home/db#password@3").Version.Should().Be("3");
    }

    [Fact]
    public async Task Caller_cancellation_does_not_arm_the_shared_auth_cooldown()
    {
        var logins = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Handler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref logins) == 1)
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                return Auth("recovered-token", 3600, true);
            }
            return ReadResponse(request);
        });
        var session = Session(handler, AppRole(), new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        var canceledRequest = session.GetTokenAsync(cts.Token);
        await entered.Task;
        await cts.CancelAsync();
        await FluentActions.Awaiting(() => canceledRequest).Should().ThrowAsync<OperationCanceledException>();

        (await session.GetTokenAsync(default)).Should().Be("recovered-token");
        logins.Should().Be(2);
    }

    [Fact]
    public async Task Version_listing_skips_soft_deleted_and_destroyed_versions()
    {
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("versions-token", 3600, true)
            : Json("{\"data\":{\"versions\":{\"3\":{\"destroyed\":false,\"deletion_time\":\"\"},\"2\":{\"destroyed\":false,\"deletion_time\":\"2026-01-01T00:00:00Z\"},\"1\":{\"destroyed\":true,\"deletion_time\":\"\"}}}}"));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        (await provider.GetVersionsAsync("home/db")).Should().Equal("3");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, SecretProviderFailureKind.InvalidReference)]
    [InlineData(HttpStatusCode.NoContent, SecretProviderFailureKind.Unavailable)]
    [InlineData(HttpStatusCode.NotFound, SecretProviderFailureKind.NotFound)]
    [InlineData(HttpStatusCode.PreconditionFailed, SecretProviderFailureKind.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, SecretProviderFailureKind.Unavailable)]
    [InlineData((HttpStatusCode)473, SecretProviderFailureKind.Unavailable)]
    [InlineData(HttpStatusCode.InternalServerError, SecretProviderFailureKind.Unavailable)]
    public async Task Kv_read_statuses_keep_their_declared_meaning(HttpStatusCode status, SecretProviderFailureKind kind)
    {
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("response-token", 3600, true) : Response(status, status == HttpStatusCode.NoContent ? "" : "rejected"));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        var error = await FluentActions.Invoking(() => provider.ReadAsync("home/db", "password"))
            .Should().ThrowAsync<SecretProviderException>();

        error.Which.Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Kv_list_without_a_metadata_path_is_an_empty_listing(HttpStatusCode status)
    {
        var handler = Handler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? Auth("list-token", 3600, true) : Response(status));
        var provider = Provider(handler, AppRole(), new FakeTimeProvider());

        (await provider.ListAsync("home/db")).Should().BeEmpty();
    }

    [Fact]
    public void Registry_rejects_duplicate_and_invalid_ids_with_entry_identity()
    {
        var handler = Handler((_, _) => Json("{}"));
        var badId = Provider(handler, AppRole(), new FakeTimeProvider(), id: "Bad_id");
        var act = () => new SecretProviderRegistry([badId]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*Bad_id*");
    }

    [Fact]
    public void Ca_validation_keeps_hostname_checks_and_accepts_the_custom_root_chain()
    {
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=Secret test root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(3));
        using var secondRootKey = RSA.Create(2048);
        var secondRootRequest = new CertificateRequest("CN=Second secret root", secondRootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        secondRootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        secondRootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var secondRoot = secondRootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(3));
        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=vault.test", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("vault.test");
        leafRequest.CertificateExtensions.Add(names.Build());
        var serial = RandomNumberGenerator.GetBytes(16);
        using var leaf = leafRequest.Create(secondRoot, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), serial);
        var roots = VaultCertificateValidation.LoadBundle($"{root.ExportCertificatePem()}\n{secondRoot.ExportCertificatePem()}");
        roots.Count.Should().Be(2);
        var callback = VaultCertificateValidation.CreateCallback(roots);
        callback(null!, leaf, new X509Chain(), System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors).Should().BeTrue();
        callback(null!, leaf, new X509Chain(), System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors | System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch).Should().BeFalse();
    }

    private static VaultAuthenticationOptions AppRole() => new()
    {
        Method = "approle",
        AppRole = new VaultAppRoleAuthOptions
        {
            RoleId = new VaultCredentialFileOptions(),
            SecretId = new VaultCredentialFileOptions()
        }
    };

    private static VaultTokenSession Session(HttpMessageHandler handler, VaultAuthenticationOptions auth, TimeProvider clock, string? namespaceName = null) =>
        new(new HttpClient(handler), new Uri("https://vault.test/"), namespaceName, auth, clock);
    private static VaultSecretProvider Provider(HttpMessageHandler handler, VaultAuthenticationOptions auth, TimeProvider clock,
        string id = "test-vault", string namespaceName = "test-ns") =>
        new(new VaultProviderOptions { Id = id, Address = "https://vault.test", KvMount = "secret", Namespace = namespaceName,
            AllowedPrefixes = ["home/"], Auth = auth }, new HttpClient(handler), clock);
    private static HttpMessageHandler Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> send) =>
        new TestHandler((request, cancellationToken) => Task.FromResult(send(request, cancellationToken)));
    private static HttpMessageHandler Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => new TestHandler(send);
    private static HttpResponseMessage ReadResponse(HttpRequestMessage request)
    {
        if (!request.Headers.Contains("X-Vault-Token")) return Response(HttpStatusCode.Forbidden);
        return Json("{\"data\":{\"data\":{\"password\":\"ok\"},\"metadata\":{\"version\":1,\"destroyed\":false,\"deletion_time\":\"\"}}}");
    }
    private static HttpResponseMessage Auth(string token, int ttl, bool renewable) => Json($"{{\"auth\":{{\"client_token\":\"{token}\",\"lease_duration\":{ttl},\"renewable\":{renewable.ToString().ToLowerInvariant()}}}}}");
    private static HttpResponseMessage Json(string value) => Response(HttpStatusCode.OK, value, "application/json");
    private static HttpResponseMessage Response(HttpStatusCode status, string body = "", string mediaType = "text/plain") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
    private static string ProjectedJwt(string audience)
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"aud\":\"" + audience + "\"}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"header.{payload}.signature";
    }
    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

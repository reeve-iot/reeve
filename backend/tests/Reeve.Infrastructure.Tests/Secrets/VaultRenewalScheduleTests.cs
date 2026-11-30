using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class VaultRenewalScheduleTests
{
    private static VaultAuthenticationOptions AppRole() => new()
    {
        Method = "approle",
        AppRole = new VaultAppRoleAuthOptions { RoleId = new VaultCredentialFileOptions(), SecretId = new VaultCredentialFileOptions() }
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("") };
    private static VaultTokenSession NewSession(HttpMessageHandler handler, VaultAuthenticationOptions auth, FakeTimeProvider clock) =>
        new(new HttpClient(handler), new Uri("https://vault.test/"), null, auth, clock);

    private static (VaultTokenSession Session, Func<TimeSpan?> FirstRenew) LeasedSession(FakeTimeProvider clock, Func<string, HttpResponseMessage?>? extra = null)
    {
        DateTimeOffset vaultExpiry = default;
        TimeSpan? firstRenew = null;
        var start = clock.GetUtcNow();
        var handler = new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var now = clock.GetUtcNow();
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                vaultExpiry = now.AddSeconds(3600);
                return Task.FromResult(Json("{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":3600,\"renewable\":true}}"));
            }
            if (path.EndsWith("/renew-self", StringComparison.Ordinal))
            {
                firstRenew ??= now - start;
                vaultExpiry = now.AddSeconds(3600);
                return Task.FromResult(Json("{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":3600,\"renewable\":true}}"));
            }
            if (path.EndsWith("lookup-self", StringComparison.Ordinal))
                return Task.FromResult(Json($"{{\"data\":{{\"ttl\":{(int)(vaultExpiry - now).TotalSeconds},\"renewable\":true}}}}"));
            return Task.FromResult(extra?.Invoke(path) ?? Json("{}"));
        });
        return (NewSession(handler, AppRole(), clock), () => firstRenew);
    }

    [Fact]
    public async Task Periodic_health_lookups_do_not_delay_renewal_past_eighty_percent()
    {
        var clock = new FakeTimeProvider();
        var (session, firstRenew) = LeasedSession(clock);
        await session.GetTokenAsync(default);
        for (var elapsed = 15; elapsed <= 3600 && firstRenew() is null; elapsed += 15)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            await session.MaintainAsync(default);
            if (elapsed % 30 == 0) await session.ValidateTokenForHealthAsync(default);
        }
        firstRenew().Should().NotBeNull();
        firstRenew()!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(48) + TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Policy_denied_reads_do_not_delay_renewal_past_eighty_percent()
    {
        var clock = new FakeTimeProvider();
        var (session, firstRenew) = LeasedSession(clock, path => path.Contains("/private", StringComparison.Ordinal) ? Status(HttpStatusCode.Forbidden) : null);
        await session.GetTokenAsync(default);
        for (var elapsed = 5; elapsed <= 3600 && firstRenew() is null; elapsed += 5)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await FluentActions.Invoking(() => session.SendAsync(HttpMethod.Get, "v1/secret/data/home/private", default))
                .Should().ThrowAsync<SecretProviderException>();
        }
        firstRenew().Should().NotBeNull();
        firstRenew()!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(48) + TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Health_lookup_keeps_the_renewal_cooldown_and_the_recorded_renew_failure()
    {
        var clock = new FakeTimeProvider();
        var renews = 0;
        var handler = new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Task.FromResult(Json("{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":100,\"renewable\":true}}"));
            if (path.EndsWith("/renew-self", StringComparison.Ordinal)) { renews++; return Task.FromResult(Status(HttpStatusCode.ServiceUnavailable)); }
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return Task.FromResult(Json("{\"data\":{\"ttl\":15,\"renewable\":true}}"));
            return Task.FromResult(Json("{}"));
        });
        var session = NewSession(handler, AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromSeconds(81));
        await session.MaintainAsync(default);
        renews.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        await session.ValidateTokenForHealthAsync(default);
        await session.MaintainAsync(default);

        renews.Should().Be(1, "a validating lookup is not a renewal and must not end the cooldown");
        session.LastAuthFailure.Should().Contain("503");
    }

    [Fact]
    public async Task Failed_relogin_after_concurrent_refusals_is_shared_by_the_queued_callers()
    {
        var logins = 0;
        var lookups = 0;
        var arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = false;
        var handler = new Handler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal))
                return Interlocked.Increment(ref logins) == 1
                    ? Json("{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":3600,\"renewable\":true}}") : Status(HttpStatusCode.ServiceUnavailable);
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) { Interlocked.Increment(ref lookups); return Status(HttpStatusCode.Forbidden); }
            if (!Volatile.Read(ref reading)) return Json("{}");
            if (Interlocked.Increment(ref arrived) == 12) allArrived.TrySetResult();
            await allArrived.Task;
            return Status(HttpStatusCode.Forbidden);
        });
        var session = NewSession(handler, AppRole(), new FakeTimeProvider());
        await session.GetTokenAsync(default);
        Volatile.Write(ref reading, true);

        var reads = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            try { using var response = await session.SendAsync(HttpMethod.Get, "v1/secret/data/home/db", default); }
            catch (SecretProviderException) { }
        })).ToArray();
        await Task.WhenAll(reads);

        logins.Should().Be(2, "the first login plus one failed relogin shared by every queued caller");
        lookups.Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_policy_denials_share_one_lookup_of_the_live_token()
    {
        var lookups = 0;
        var arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = false;
        var handler = new Handler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Json("{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":3600,\"renewable\":true}}");
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) { Interlocked.Increment(ref lookups); return Json("{\"data\":{\"ttl\":3000,\"renewable\":true}}"); }
            if (!Volatile.Read(ref reading)) return Json("{}");
            if (Interlocked.Increment(ref arrived) == 12) allArrived.TrySetResult();
            await allArrived.Task;
            return Status(HttpStatusCode.Forbidden);
        });
        var session = NewSession(handler, AppRole(), new FakeTimeProvider());
        await session.GetTokenAsync(default);
        Volatile.Write(ref reading, true);

        var reads = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
            (await FluentActions.Invoking(() => session.SendAsync(HttpMethod.Get, "v1/secret/data/home/private", default))
                .Should().ThrowAsync<SecretProviderException>()).Which.Kind)).ToArray();
        var kinds = await Task.WhenAll(reads);

        kinds.Should().NotBeEmpty().And.OnlyContain(kind => kind == SecretProviderFailureKind.Forbidden);
        lookups.Should().Be(1);
    }

    [Fact]
    public async Task Refused_health_lookup_recovers_the_token_through_the_read_refusal_path()
    {
        var logins = 0;
        var handler = new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal))
                return Task.FromResult(Json($"{{\"auth\":{{\"client_token\":\"t{Interlocked.Increment(ref logins)}\",\"lease_duration\":3600,\"renewable\":true}}}}"));
            if (path.EndsWith("lookup-self", StringComparison.Ordinal))
                return Task.FromResult(request.Headers.GetValues("X-Vault-Token").Single() == "t1" ? Status(HttpStatusCode.Forbidden) : Json("{\"data\":{\"ttl\":3500}}"));
            return Task.FromResult(Json("{}"));
        });
        var session = NewSession(handler, AppRole(), new FakeTimeProvider());
        await session.GetTokenAsync(default);

        await session.ValidateTokenForHealthAsync(default);

        logins.Should().Be(2);
        (await session.GetTokenAsync(default)).Should().Be("t2");
    }

    [Fact]
    public async Task Refused_token_file_value_is_not_looked_up_again_until_the_file_changes()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "good-token");
            var lookups = new List<string>();
            var handler = new Handler(request =>
            {
                var token = request.Headers.GetValues("X-Vault-Token").Single();
                if (!request.RequestUri!.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal)) return Task.FromResult(Json("{}"));
                lock (lookups) lookups.Add(token);
                return Task.FromResult(token == "bad-token" ? Status(HttpStatusCode.Forbidden) : Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}"));
            });
            var session = NewSession(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, new FakeTimeProvider());
            await session.GetTokenAsync(default);
            await File.WriteAllTextAsync(file, "bad-token");

            for (var attempt = 0; attempt < 5; attempt++) (await session.GetTokenAsync(default)).Should().Be("good-token");
            lookups.Count(token => token == "bad-token").Should().Be(1);

            await File.WriteAllTextAsync(file, "better-token");
            (await session.GetTokenAsync(default)).Should().Be("better-token");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Dead_token_file_value_is_not_looked_up_on_every_read()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "sink-token");
            var lookups = 0;
            var handler = new Handler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("lookup-self", StringComparison.Ordinal))
                    return Task.FromResult(Interlocked.Increment(ref lookups) == 1 ? Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}") : Status(HttpStatusCode.Forbidden));
                return Task.FromResult(Status(HttpStatusCode.Forbidden));
            });
            var session = NewSession(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, new FakeTimeProvider());
            await session.GetTokenAsync(default);

            for (var attempt = 0; attempt < 5; attempt++)
                await FluentActions.Invoking(() => session.SendAsync(HttpMethod.Get, "v1/secret/data/home/db", default))
                    .Should().ThrowAsync<SecretProviderException>();

            lookups.Should().Be(2, "the initial validation plus one refusal check; later reads wait for a changed file");
        }
        finally { File.Delete(file); }
    }

    private static Handler LeaseHandler(Func<HttpRequestMessage, HttpResponseMessage?> special) => new(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/login", StringComparison.Ordinal)) return Task.FromResult(Json("{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":100,\"renewable\":true}}"));
        return Task.FromResult(special(request) ?? Json("{}"));
    });

    private static Task DeniedReadAsync(VaultTokenSession session) =>
        FluentActions.Invoking(() => session.SendAsync(HttpMethod.Get, "v1/secret/data/home/private", default)).Should().ThrowAsync<SecretProviderException>();

    [Fact]
    public async Task A_lookup_that_reports_a_slightly_shorter_lease_does_not_postpone_the_due_renewal()
    {
        var clock = new FakeTimeProvider();
        var renews = 0;
        var session = NewSession(LeaseHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/renew-self", StringComparison.Ordinal)) { renews++; return Json("{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":100,\"renewable\":true}}"); }
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return Json("{\"data\":{\"ttl\":59,\"renewable\":true}}");
            return path.Contains("/private", StringComparison.Ordinal) ? Status(HttpStatusCode.Forbidden) : null;
        }), AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromSeconds(40));
        await DeniedReadAsync(session);

        clock.Advance(TimeSpan.FromSeconds(41));
        await session.MaintainAsync(default);

        renews.Should().Be(1, "the original eighty percent point has passed and a lookup may only bring renewal forward");
    }

    [Fact]
    public async Task A_lookup_that_reports_a_longer_lease_does_not_extend_a_renewable_token()
    {
        var clock = new FakeTimeProvider();
        var session = NewSession(LeaseHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/renew-self", StringComparison.Ordinal)) return Status(HttpStatusCode.ServiceUnavailable);
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) return Json("{\"data\":{\"ttl\":1000,\"renewable\":true}}");
            return path.Contains("/private", StringComparison.Ordinal) ? Status(HttpStatusCode.Forbidden) : null;
        }), AppRole(), clock);
        await session.GetTokenAsync(default);
        clock.Advance(TimeSpan.FromSeconds(10));
        await DeniedReadAsync(session);

        clock.Advance(TimeSpan.FromSeconds(91));

        await FluentActions.Invoking(() => session.GetTokenAsync(default)).Should().ThrowAsync<SecretProviderException>();
    }

    [Fact]
    public async Task A_failed_recovery_is_attempted_again_once_its_shared_outcome_has_aged_out()
    {
        var clock = new FakeTimeProvider();
        var lookups = 0;
        var session = NewSession(LeaseHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("lookup-self", StringComparison.Ordinal)) { lookups++; return Status(HttpStatusCode.ServiceUnavailable); }
            return path.Contains("/private", StringComparison.Ordinal) ? Status(HttpStatusCode.Forbidden) : null;
        }), AppRole(), clock);
        await session.GetTokenAsync(default);

        await DeniedReadAsync(session);
        clock.Advance(TimeSpan.FromSeconds(10));
        await DeniedReadAsync(session);
        lookups.Should().Be(1, "the failure is shared for 15 s");

        clock.Advance(TimeSpan.FromSeconds(6));
        await DeniedReadAsync(session);

        lookups.Should().Be(2);
    }

    [Fact]
    public async Task A_failed_recovery_of_one_token_does_not_block_recovery_of_the_next_token()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "token-a");
            var lookupsOfB = 0;
            var lookupsOfA = 0;
            var handler = new Handler(request =>
            {
                var token = request.Headers.GetValues("X-Vault-Token").Single();
                if (!request.RequestUri!.AbsolutePath.EndsWith("lookup-self", StringComparison.Ordinal)) return Task.FromResult(Status(HttpStatusCode.Forbidden));
                if (token == "token-b") lookupsOfB++;
                if (token == "token-a" && ++lookupsOfA > 1) return Task.FromResult(Status(HttpStatusCode.Forbidden));
                return Task.FromResult(Json("{\"data\":{\"ttl\":3600,\"renewable\":true}}"));
            });
            var session = NewSession(handler, new VaultAuthenticationOptions { Method = "token", Token = new VaultTokenAuthOptions { File = file } }, new FakeTimeProvider());
            await session.GetTokenAsync(default);
            await DeniedReadAsync(session);
            await File.WriteAllTextAsync(file, "token-b");
            (await session.GetTokenAsync(default)).Should().Be("token-b");
            lookupsOfB.Should().Be(1);

            await DeniedReadAsync(session);

            lookupsOfB.Should().Be(2, "the refusal of token-a is not an outcome for token-b");
        }
        finally { File.Delete(file); }
    }
}

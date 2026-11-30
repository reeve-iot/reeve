using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class ManagedOidcLocalLoginTests
{
    private const string Declared = "https://idp.example";

    private readonly FakeTimeProvider time = new();
    private readonly Reporter reporter = new();
    private readonly OidcWarningLog log = new();
    private readonly ManagedOidcLocalLogin localLogin = new();
    private readonly IFeatureConfig<OidcConfig> feature = Substitute.For<IFeatureConfig<OidcConfig>>();

    private ManagedOidcLocalLoginMonitor Monitor(IServiceScopeFactory? scopes = null) =>
        new(scopes ?? Substitute.For<IServiceScopeFactory>(), feature, localLogin, reporter, time, log);

    private static OidcConfig Config(bool disableLocalLogin, string issuer = Declared) =>
        new(true, disableLocalLogin,
        [
            new OidcProviderConfig(Guid.NewGuid(), "idp", issuer, issuer + "/.well-known/openid-configuration", issuer + "/authorize",
                issuer + "/token", "client", "secret", "openid", "/callback", false, false, null, false, false),
        ]);

    [Fact]
    public void Local_login_is_enabled_unless_the_rule_holds_for_this_very_record()
    {
        var config = Config(disableLocalLogin: true);

        localLogin.Effective(config).DisableLocalLogin.Should().BeFalse();

        localLogin.Record(config, holds: true);
        localLogin.Effective(config).Should().BeSameAs(config);
        localLogin.Effective(Config(disableLocalLogin: true)).DisableLocalLogin.Should().BeFalse();

        localLogin.Record(config, holds: false);
        localLogin.Effective(config).DisableLocalLogin.Should().BeFalse();
    }

    [Fact]
    public void A_record_that_never_disabled_local_login_is_unchanged()
    {
        var config = Config(disableLocalLogin: false);

        localLogin.Effective(config).Should().BeSameAs(config);
    }

    [Fact]
    public void Changed_releases_the_waiters_of_this_round_and_announces_the_record()
    {
        var waiting = localLogin.Next;
        var config = Config(disableLocalLogin: false);

        localLogin.Announced.Should().BeNull();
        localLogin.Changed(config);

        waiting.IsCompleted.Should().BeTrue();
        localLogin.Next.IsCompleted.Should().BeFalse();
        localLogin.Announced.Should().BeSameAs(config);
    }

    [Fact]
    public async Task With_no_record_at_all_there_is_nothing_to_evaluate()
    {
        (await Monitor().EvaluateAsync(CancellationToken.None)).Should().BeNull();

        reporter.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_record_that_keeps_local_login_clears_the_alert_and_holds()
    {
        var config = Config(disableLocalLogin: false);
        feature.TryGet().Returns(config);

        (await Monitor().EvaluateAsync(CancellationToken.None)).Should().BeSameAs(config);

        localLogin.Holds(config).Should().BeTrue();
        reporter.Cleared.Should().Equal("oidc-local-login");
    }

    [Fact]
    public async Task The_announced_record_wins_over_the_one_the_feature_holds()
    {
        var announced = Config(disableLocalLogin: false);
        feature.TryGet().Returns(Config(disableLocalLogin: true));
        localLogin.Changed(announced);

        (await Monitor().EvaluateAsync(CancellationToken.None)).Should().BeSameAs(announced);
    }

    [Fact]
    public async Task The_rule_is_evaluated_at_start_again_when_the_record_changes_and_again_when_the_interval_passes()
    {
        feature.TryGet().Returns(Config(disableLocalLogin: false));
        var monitor = Monitor();
        try
        {
            await monitor.StartAsync(CancellationToken.None);
            await reporter.NextAsync();

            localLogin.Changed(Config(disableLocalLogin: false));
            await reporter.NextAsync();
            reporter.Cleared.Should().HaveCount(2);

            var before = reporter.Count;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (reporter.Count == before)
            {
                time.Advance(ManagedOidcLocalLoginMonitor.Interval);
                await Task.Yield();
                deadline.Token.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None);
        }

        monitor.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task An_evaluation_that_fails_is_logged_and_the_next_round_still_runs()
    {
        feature.TryGet().Returns(Config(disableLocalLogin: true));
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ => throw new InvalidOperationException("database is down"));
        var monitor = Monitor(scopes);
        try
        {
            await monitor.StartAsync(CancellationToken.None);
            await log.NextWarningAsync();

            localLogin.Changed(Config(disableLocalLogin: false));
            await reporter.NextAsync();
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None);
        }

        log.Warnings.Should().ContainSingle();
        reporter.Cleared.Should().Equal("oidc-local-login");
    }

    private sealed class Reporter : IManagedConfigurationReporter
    {
        private readonly SemaphoreSlim signal = new(0);
        private readonly List<string> cleared = [];

        public IReadOnlyList<string> Cleared
        {
            get
            {
                lock (cleared) return cleared.ToArray();
            }
        }


        public int Count
        {
            get
            {
                lock (cleared) return cleared.Count;
            }
        }

        public async Task NextAsync() =>
            (await signal.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("the rule should have been evaluated");

        public void Valid(string feature)
        {
            lock (cleared) cleared.Add(feature);
            signal.Release();
        }

        public void Invalid(string feature, string reason) =>
            throw new InvalidOperationException($"unexpected alert {feature}: {reason}");
    }
}

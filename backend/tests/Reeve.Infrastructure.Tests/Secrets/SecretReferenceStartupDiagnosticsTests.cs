using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Auditing;
using Reeve.Application.Auditing;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretReferenceStartupDiagnosticsTests
{
    [Fact]
    public async Task Startup_scan_resolves_each_reference_once_and_counts_unresolved_occurrences()
    {
        const string working = "home:apps/reeve#token";
        const string missing = "gone:apps/reeve#token";
        var occurrences = new[]
        {
            new SecretReferenceOccurrence(working, "plugin-instance", "instance-1", "password"),
            new SecretReferenceOccurrence(missing, "workload", "workload-1", "credential"),
            new SecretReferenceOccurrence(missing, "setting", "deployment", "ApiToken")
        };
        var references = Substitute.For<ISecretReferenceReader>();
        references.GetSecretReferenceOccurrencesAsync(Arg.Any<CancellationToken>()).Returns(occurrences);
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        using var started = new CancellationTokenSource();
        lifetime.ApplicationStarted.Returns(started.Token);
        var audit = Substitute.For<IAuditWriteConfirmation>();
        audit.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        var services = new ServiceCollection();
        services.AddSingleton(audit);
        using var provider = services.BuildServiceProvider();
        var auditor = new SecretResolutionFailureAuditor(provider.GetRequiredService<IServiceScopeFactory>());
        var innerResolver = Substitute.For<ISecretResolver>();
        innerResolver.ResolveAsync(working, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretValue("not logged")));
        innerResolver.ResolveAsync(missing, Arg.Any<CancellationToken>()).Returns<Task<SecretValue>>(_ =>
            throw new SecretProviderException(SecretProviderFailureKind.UnknownProvider, "missing"));
        var resolver = new CachedSecretResolver(innerResolver, new KnownSecretRegistry(), auditor);
        var snapshot = new SecretDiagnosticsSnapshot();
        var service = new SecretReferenceStartupDiagnosticsService(references, resolver, snapshot,
            NullLogger<SecretReferenceStartupDiagnosticsService>.Instance, lifetime, TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        started.Cancel();
        await service.ExecuteTask!;

        snapshot.UnresolvedReferenceCount.Should().Be(2);
        await innerResolver.Received(1).ResolveAsync(working, Arg.Any<CancellationToken>());
        await innerResolver.Received(1).ResolveAsync(missing, Arg.Any<CancellationToken>());
        await resolver.RefreshAsync([missing]);
        await audit.Received(1).TryWriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed"
            && System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Contains(missing)), Arg.Any<CancellationToken>());
        snapshot.UnresolvedReferencesAsOf.Should().NotBeNull();
    }

    [Fact]
    public async Task Startup_scan_does_not_put_startup_settings_in_the_shared_secret_cache()
    {
        const string settingReference = "home:apps/startup#password";
        var references = Substitute.For<ISecretReferenceReader>();
        references.GetSecretReferenceOccurrencesAsync(Arg.Any<CancellationToken>()).Returns(
            [new SecretReferenceOccurrence(settingReference, "setting", "deployment", "Database:Password")]);
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        using var started = new CancellationTokenSource();
        lifetime.ApplicationStarted.Returns(started.Token);
        var provider = Substitute.For<ISecretResolver>();
        provider.ResolveAsync(settingReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretValue("startup-only")));
        var cachedResolver = new CachedSecretResolver(provider, new KnownSecretRegistry(), new NullSecretResolutionFailureAuditor());
        var service = new SecretReferenceStartupDiagnosticsService(references, cachedResolver, new SecretDiagnosticsSnapshot(),
            NullLogger<SecretReferenceStartupDiagnosticsService>.Instance, lifetime, TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        started.Cancel();
        await service.ExecuteTask!;

        cachedResolver.TryGetCachedValue(settingReference, out _).Should().BeFalse();
        await provider.Received(1).ResolveAsync(settingReference, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_scan_is_unknown_instead_of_zero()
    {
        var references = Substitute.For<ISecretReferenceReader>();
        references.GetSecretReferenceOccurrencesAsync(Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<SecretReferenceOccurrence>>>(
            _ => throw new InvalidOperationException("database unavailable"));
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        using var started = new CancellationTokenSource();
        lifetime.ApplicationStarted.Returns(started.Token);
        var snapshot = new SecretDiagnosticsSnapshot();
        var service = new SecretReferenceStartupDiagnosticsService(references, Substitute.For<ISecretResolver>(), snapshot,
            NullLogger<SecretReferenceStartupDiagnosticsService>.Instance, lifetime, TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        started.Cancel();
        await service.StopAsync(CancellationToken.None);

        snapshot.UnresolvedReferenceCount.Should().BeNull();
        snapshot.UnresolvedReferencesAsOf.Should().BeNull();
    }

    [Fact]
    public async Task A_scan_that_failed_is_retried_until_it_completes_so_the_count_does_not_stay_unknown()
    {
        var calls = 0;
        var references = Substitute.For<ISecretReferenceReader>();
        references.GetSecretReferenceOccurrencesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Interlocked.Increment(ref calls) == 1
                ? throw new InvalidOperationException("database unavailable")
                : Task.FromResult<IReadOnlyList<SecretReferenceOccurrence>>([]));
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        using var started = new CancellationTokenSource();
        lifetime.ApplicationStarted.Returns(started.Token);
        var snapshot = new SecretDiagnosticsSnapshot();
        var time = new CountingTime();
        var service = new SecretReferenceStartupDiagnosticsService(references, Substitute.For<ISecretResolver>(), snapshot,
            NullLogger<SecretReferenceStartupDiagnosticsService>.Instance, lifetime, time);

        await service.StartAsync(CancellationToken.None);
        started.Cancel();
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the failed scan registered its retry delay");
        time.Advance(SecretReferenceStartupDiagnosticsService.RetryDelay);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        snapshot.UnresolvedReferenceCount.Should().Be(0);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task A_failed_startup_attempt_keeps_the_count_a_refresh_scan_recorded_meanwhile()
    {
        var calls = 0;
        var snapshot = new SecretDiagnosticsSnapshot();
        var time = new CountingTime();
        var references = Substitute.For<ISecretReferenceReader>();
        references.GetSecretReferenceOccurrencesAsync(Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<SecretReferenceOccurrence>>>(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                snapshot.RecordScan(5, time.GetUtcNow());
            throw new InvalidOperationException("database unavailable");
        });
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        using var started = new CancellationTokenSource();
        lifetime.ApplicationStarted.Returns(started.Token);
        var service = new SecretReferenceStartupDiagnosticsService(references, Substitute.For<ISecretResolver>(), snapshot,
            NullLogger<SecretReferenceStartupDiagnosticsService>.Instance, lifetime, time);

        await service.StartAsync(CancellationToken.None);
        started.Cancel();
        for (var retry = 1; retry <= 2; retry++)
        {
            await CountingTime.UntilAsync(() => time.Timers >= retry, "the failed scan registered its retry delay");
            time.Advance(SecretReferenceStartupDiagnosticsService.RetryDelay);
        }
        await CountingTime.UntilAsync(() => Volatile.Read(ref calls) >= 3, "the third attempt ran");
        await service.StopAsync(CancellationToken.None);

        snapshot.UnresolvedReferenceCount.Should().Be(5);
    }

    [Fact]
    public async Task Startup_scan_audits_non_provider_failures_once_as_invalid_reference()
    {
        const string reference = "home:apps/reeve#token";
        var audit = Substitute.For<IAuditWriteConfirmation>();
        audit.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        var services = new ServiceCollection();
        services.AddSingleton(audit);
        using var provider = services.BuildServiceProvider();
        var auditor = new SecretResolutionFailureAuditor(provider.GetRequiredService<IServiceScopeFactory>());
        var innerResolver = Substitute.For<ISecretResolver>();
        innerResolver.ResolveAsync(reference, Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new InvalidOperationException("unexpected provider exception"));
        var references = Substitute.For<ISecretReferenceReader>();
        references.GetSecretReferenceOccurrencesAsync(Arg.Any<CancellationToken>()).Returns(
            [new SecretReferenceOccurrence(reference, "workload", "workload-1", "password")]);
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        using var started = new CancellationTokenSource();
        lifetime.ApplicationStarted.Returns(started.Token);
        var service = new SecretReferenceStartupDiagnosticsService(references,
            new CachedSecretResolver(innerResolver, new KnownSecretRegistry(), auditor), new SecretDiagnosticsSnapshot(),
            NullLogger<SecretReferenceStartupDiagnosticsService>.Instance, lifetime, TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        started.Cancel();
        await service.ExecuteTask!;

        await audit.Received(1).TryWriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed"
            && System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Contains("InvalidReference")), Arg.Any<CancellationToken>());
    }
}

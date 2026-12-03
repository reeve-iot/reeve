using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Egress;

public sealed class PoolTlsTrustTests
{
    private const SslPolicyErrors ChainErrors = SslPolicyErrors.RemoteCertificateChainErrors;

    [Fact]
    public void A_certificate_the_platform_accepts_asks_the_backend_nothing()
    {
        using var rig = new Rig();

        var trusted = rig.Trust.IsTrusted(null, null, SslPolicyErrors.None);
        var viaCallback = rig.Trust.ValidationCallback(new object(), null, null, SslPolicyErrors.None);

        trusted.Should().BeTrue();
        viaCallback.Should().BeTrue();
        rig.Backend.Calls.Should().BeEmpty();
    }

    [Fact]
    public void A_name_mismatch_is_untrusted_and_asks_the_backend_nothing()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = ca.Pem;

        var trusted = rig.Trust.IsTrusted(leaf, null, SslPolicyErrors.RemoteCertificateNameMismatch);

        trusted.Should().BeFalse();
        rig.Backend.Calls.Should().BeEmpty();
    }

    [Fact]
    public void A_leaf_under_a_listed_root_is_trusted_and_the_roots_are_fetched_once()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = ca.Pem;

        var first = rig.Trust.IsTrusted(leaf, null, ChainErrors);
        var second = rig.Trust.ValidationCallback(new object(), leaf, null, ChainErrors);

        (first, second).Should().Be((true, true));
        var call = rig.Backend.Calls.Should().ContainSingle().Subject;
        call.Target.Should().Be(EgressTargets.TlsRoots);
        call.Request.Should().Be(new InstanceRef(rig.InstanceId));
        (call.Options with { Binding = null }).Should().Be(new PoolCallOptions(PoolTlsTrust.RootsDeadline, null, PoolOwners.Instance(rig.InstanceId), Class: PoolCallClass.Urgent));
    }

    [Fact]
    public void A_leaf_under_a_root_the_operator_did_not_list_is_untrusted()
    {
        using var ca = new TestCa();
        using var listed = new TestCa("Reeve listed CA");
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = listed.Pem;

        rig.Trust.IsTrusted(leaf, null, ChainErrors).Should().BeFalse();
    }

    [Fact]
    public void A_fetch_that_fails_answers_untrusted_and_the_next_validation_asks_again()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = ca.Pem;
        rig.Backend.Before = (_, _, _) => throw new PoolCallException(HostFaultCodes.HostFailed, "the backend failed");

        var failed = rig.Trust.IsTrusted(leaf, null, ChainErrors);
        rig.Backend.Before = null;
        var recovered = rig.Trust.IsTrusted(leaf, null, ChainErrors);
        var kept = rig.Trust.IsTrusted(leaf, null, ChainErrors);

        (failed, recovered, kept).Should().Be((false, true, true));
        rig.Backend.Requests<InstanceRef>(EgressTargets.TlsRoots).Should().HaveCount(2);
        rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public void An_answer_over_the_size_limit_is_a_failed_fetch()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = ca.Pem + new string(' ', PoolTlsTrust.MaxRootsPemLength);

        var trusted = rig.Trust.IsTrusted(leaf, null, ChainErrors);
        rig.Trust.IsTrusted(leaf, null, ChainErrors);

        trusted.Should().BeFalse();
        rig.Backend.Requests<InstanceRef>(EgressTargets.TlsRoots).Should().HaveCount(2);
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public void An_answer_that_is_not_a_list_of_certificates_is_a_failed_fetch()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n";

        var trusted = rig.Trust.IsTrusted(leaf, null, ChainErrors);

        trusted.Should().BeFalse();
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Validations_that_run_together_fetch_the_roots_once()
    {
        const int validators = 4;
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = ca.Pem;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var threads = new ConcurrentBag<Thread>();
        rig.Backend.Before = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        var validations = Enumerable.Range(0, validators)
            .Select(_ => Task.Factory.StartNew(
                () =>
                {
                    threads.Add(Thread.CurrentThread);
                    return rig.Trust.IsTrusted(leaf, null, ChainErrors);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToList();
        try
        {
            await Guarded.For(entered.Task, "the roots call");
            var settled = await Task.Run(() => SpinWait.SpinUntil(() => threads.Count == validators && threads.All(IsBlocked), TimeSpan.FromSeconds(60)));
            settled.Should().BeTrue("every validation must be waiting for the roots before the first answer is released");
        }
        finally
        {
            release.SetResult();
        }

        var verdicts = await Guarded.For(Task.WhenAll(validations), "the validations");

        verdicts.Should().OnlyContain(verdict => verdict);
        rig.Backend.Requests<InstanceRef>(EgressTargets.TlsRoots).Should().ContainSingle();
    }

    [Fact]
    public async Task A_fetch_that_ends_after_the_disposal_is_refused_and_not_kept()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        using var rig = new Rig();
        rig.Backend.RootsPem = ca.Pem;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.Before = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        var validation = Task.Run(() => rig.Trust.IsTrusted(leaf, null, ChainErrors));
        try
        {
            await Guarded.For(entered.Task, "the roots call");
            rig.Trust.Dispose();
        }
        finally
        {
            release.SetResult();
        }

        var verdict = await Guarded.For(validation, "the validation");
        var later = rig.Trust.IsTrusted(leaf, null, ChainErrors);

        (verdict, later).Should().Be((false, false));
        rig.Backend.Requests<InstanceRef>(EgressTargets.TlsRoots).Should().ContainSingle();
    }

    [Fact]
    public async Task The_validation_callback_judges_a_real_handshake_by_the_listed_roots()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        await using var server = new LoopbackTlsServer(leaf);
        using var rig = new Rig();
        rig.Backend.RootsPem = ca.Pem;

        var matching = await Guarded.For(server.ConnectAsync("granted.test", rig.Trust.ValidationCallback), "the matching handshake");
        var mismatched = await Guarded.For(server.ConnectAsync("other.test", rig.Trust.ValidationCallback), "the mismatched handshake");

        matching.Should().BeTrue();
        mismatched.Should().BeFalse();
    }

    private static bool IsBlocked(Thread thread) => thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin);

    private sealed class Rig : IDisposable
    {
        public Rig() => Trust = new PoolTlsTrust(InstanceId, new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), Backend), Logs.CreateLogger("trust"));

        public Guid InstanceId { get; } = Guid.NewGuid();

        public EgressBackend Backend { get; } = new();

        public RecordingLoggerFactory Logs { get; } = new();

        public PoolTlsTrust Trust { get; }

        public void Dispose() => Trust.Dispose();
    }
}

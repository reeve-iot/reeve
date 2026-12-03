using System.Net.Security;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Egress;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Egress;

public sealed class PoolTlsReportsTests
{
    private static readonly DateTimeOffset NotBefore = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset NotAfter = new(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task A_rejection_is_sent_with_the_certificates_details()
    {
        await using var rig = new Rig();
        var rejection = new TlsRejection(
            "CN=Some CA", SslPolicyErrors.RemoteCertificateChainErrors, ["UntrustedRoot"], "CN=granted.test", NotBefore, NotAfter, "ABCDEF");

        rig.Reports.Rejected("granted.test", 8443, rejection);

        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsRejected, 1);
        var call = rig.Backend.Calls.Should().ContainSingle().Subject;
        call.Request.Should().BeEquivalentTo(new TlsRejectedRequest(
            rig.InstanceId, "granted.test", 8443, "CN=Some CA", (int)SslPolicyErrors.RemoteCertificateChainErrors, ["UntrustedRoot"],
            "CN=granted.test", NotBefore, NotAfter, "ABCDEF"));
        (call.Options with { Binding = null }).Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Instance(rig.InstanceId)));
    }

    [Fact]
    public async Task Text_a_server_chose_is_cut_to_what_the_backend_accepts()
    {
        await using var rig = new Rig();
        var rejection = new TlsRejection(
            "CN=Bad\u0007CA" + new string('x', 5000),
            SslPolicyErrors.RemoteCertificateChainErrors,
            Enumerable.Range(0, 40).Select(number => $"Status{number}\n{new string('y', 200)}").ToList(),
            "CN=\u001b[31m" + new string('z', 5000),
            NotBefore,
            NotAfter,
            new string('a', 500));

        rig.Reports.Rejected("granted.test", 443, rejection);

        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsRejected, 1);
        var sent = rig.Backend.Requests<TlsRejectedRequest>(EgressTargets.TlsRejected).Single();
        sent.Issuer.Should().StartWith("CN=Bad").And.HaveLength(TlsReportLimits.CertificateTextLength).And.NotContain("\u0007");
        sent.Subject.Should().HaveLength(TlsReportLimits.CertificateTextLength).And.NotContain("\u001b");
        sent.ThumbprintSha256.Should().HaveLength(TlsReportLimits.ThumbprintLength);
        sent.ChainStatus.Should().HaveCount(TlsReportLimits.ChainStatusCount);
        sent.ChainStatus.Should().OnlyContain(status => status.Length == TlsReportLimits.ChainStatusLength && !status.Contains('\n'));
    }

    [Fact]
    public async Task The_first_accepted_handshake_of_a_host_is_sent_and_the_second_is_not()
    {
        await using var rig = new Rig();

        rig.Reports.Accepted("granted.test", 443);
        rig.Reports.Accepted("granted.test", 443);
        rig.Reports.Accepted("granted.test", 8443);
        rig.Reports.Accepted("other.test", 443);

        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsAccepted, 3);
        await rig.DisposeAsync();
        rig.Backend.Requests<TlsAcceptedRequest>(EgressTargets.TlsAccepted).Select(request => (request.Host, request.Port))
            .Should().Equal(("granted.test", 443), ("granted.test", 8443), ("other.test", 443));
    }

    [Fact]
    public async Task An_acceptance_after_a_rejection_is_sent_again()
    {
        await using var rig = new Rig();
        var rejection = new TlsRejection("CN=Some CA", SslPolicyErrors.RemoteCertificateChainErrors, [], null, null, null, null);

        rig.Reports.Accepted("granted.test", 443);
        rig.Reports.Rejected("granted.test", 443, rejection);
        rig.Reports.Rejected("granted.test", 443, rejection);
        rig.Reports.Accepted("granted.test", 443);
        rig.Reports.Accepted("granted.test", 443);

        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsAccepted, 2);
        await rig.DisposeAsync();
        rig.Backend.Calls.Select(call => call.Target).Should().Equal(
            EgressTargets.TlsAccepted, EgressTargets.TlsRejected, EgressTargets.TlsRejected, EgressTargets.TlsAccepted);
    }

    [Fact]
    public async Task Reports_past_the_capacity_are_dropped_and_the_caller_never_waits()
    {
        await using var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.Before = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var rejection = new TlsRejection("CN=Some CA", SslPolicyErrors.RemoteCertificateChainErrors, [], null, null, null, null);
        rig.Reports.Rejected("granted.test", 443, rejection);
        await Guarded.For(entered.Task, "the first send");

        var writing = Task.Run(() =>
        {
            for (var number = 0; number < PoolTlsReports.Capacity + 10; number++)
            {
                rig.Reports.Rejected($"host-{number}.test", 443, rejection);
            }
        });
        await Guarded.For(writing, "the writes, which must not wait for the stuck send");
        release.SetResult();
        await rig.DisposeAsync();

        rig.Backend.Requests<TlsRejectedRequest>(EgressTargets.TlsRejected).Should().HaveCount(1 + PoolTlsReports.Capacity);
    }

    [Fact]
    public async Task A_dropped_acceptance_is_sent_when_the_host_is_accepted_again()
    {
        await using var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.Before = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var rejection = new TlsRejection("CN=Some CA", SslPolicyErrors.RemoteCertificateChainErrors, [], null, null, null, null);
        rig.Reports.Rejected("busy.test", 443, rejection);
        await Guarded.For(entered.Task, "the first send");
        for (var number = 0; number < PoolTlsReports.Capacity; number++)
        {
            rig.Reports.Rejected($"host-{number}.test", 443, rejection);
        }

        rig.Reports.Accepted("late.test", 443);
        release.SetResult();
        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsRejected, 1 + PoolTlsReports.Capacity);
        rig.Reports.Accepted("late.test", 443);
        await rig.DisposeAsync();

        rig.Backend.Requests<TlsAcceptedRequest>(EgressTargets.TlsAccepted).Should().ContainSingle()
            .Which.Host.Should().Be("late.test");
    }

    [Fact]
    public async Task A_failed_send_is_dropped_and_the_next_report_is_still_sent()
    {
        await using var rig = new Rig();
        var sends = 0;
        rig.Backend.Before = (_, _, _) => Interlocked.Increment(ref sends) == 1
            ? throw new PoolCallException(HostFaultCodes.HostFailed, "the backend failed")
            : Task.CompletedTask;

        rig.Reports.Accepted("first.test", 443);
        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsAccepted, 1);
        rig.Reports.Accepted("second.test", 443);

        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsAccepted, 2);
        await rig.DisposeAsync();
        rig.Backend.Requests<TlsAcceptedRequest>(EgressTargets.TlsAccepted).Select(request => request.Host).Should().Equal("first.test", "second.test");
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task An_acceptance_whose_send_failed_is_sent_when_the_host_is_accepted_again()
    {
        await using var rig = new Rig();
        var sends = 0;
        rig.Backend.Before = (_, _, _) => Interlocked.Increment(ref sends) == 1
            ? throw new PoolCallException(HostFaultCodes.HostFailed, "the backend failed")
            : Task.CompletedTask;

        rig.Reports.Accepted("granted.test", 443);
        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsAccepted, 1);
        await Guarded.For(rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Debug && entry.Message.StartsWith("A report about a certificate was dropped", StringComparison.Ordinal)), "the dropped report");
        rig.Reports.Accepted("granted.test", 443);
        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsAccepted, 2);

        await rig.DisposeAsync();
        rig.Backend.Requests<TlsAcceptedRequest>(EgressTargets.TlsAccepted).Select(request => (request.Host, request.Port))
            .Should().Equal(("granted.test", 443), ("granted.test", 443));
    }

    [Fact]
    public async Task Text_is_never_cut_inside_a_surrogate_pair_and_a_lone_surrogate_becomes_a_question_mark()
    {
        await using var rig = new Rig();
        var straddling = new string('x', TlsReportLimits.CertificateTextLength - 1) + "\U0001F600" + "tail";
        var lone = "CN=\uD800a\uDC00b";
        var rejection = new TlsRejection(straddling, SslPolicyErrors.RemoteCertificateChainErrors, [lone], lone, null, null, null);

        rig.Reports.Rejected("granted.test", 443, rejection);

        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsRejected, 1);
        var sent = rig.Backend.Requests<TlsRejectedRequest>(EgressTargets.TlsRejected).Single();
        Printable(sent.Issuer).Should().Be(new string('x', TlsReportLimits.CertificateTextLength - 1));
        Printable(sent.Subject!).Should().Be("CN=?a?b");
        sent.ChainStatus.Select(Printable).Should().Equal("CN=?a?b");
        var serialize = () => JsonSerializer.Serialize(sent, PoolEgressJson.Default.TlsRejectedRequest);
        serialize.Should().NotThrow();
    }

    [Fact]
    public async Task A_surrogate_pair_inside_the_limit_is_kept()
    {
        await using var rig = new Rig();
        var rejection = new TlsRejection("CN=\U0001F600", SslPolicyErrors.RemoteCertificateChainErrors, [], null, null, null, null);

        rig.Reports.Rejected("granted.test", 443, rejection);

        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsRejected, 1);
        rig.Backend.Requests<TlsRejectedRequest>(EgressTargets.TlsRejected).Single().Issuer.Should().Be("CN=\U0001F600");
    }

    [Fact]
    public async Task Disposing_gives_up_on_a_send_that_never_ends()
    {
        var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.Before = async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        rig.Reports.Accepted("stuck.test", 443);
        await Guarded.For(entered.Task, "the stuck send");

        var disposing = rig.DisposeAsync().AsTask();
        await Guarded.For(rig.Time.WhenTimerCreated(PoolTlsReports.DrainBudget), "the drain timer");
        rig.Time.Advance(PoolTlsReports.DrainBudget);

        await Guarded.For(disposing, "the disposal");
    }

    [Fact]
    public async Task Reports_after_disposal_are_ignored_without_throwing()
    {
        var rig = new Rig();
        await rig.DisposeAsync();

        var after = () =>
        {
            rig.Reports.Accepted("granted.test", 443);
            rig.Reports.Rejected("granted.test", 443, new TlsRejection("CN=Some CA", SslPolicyErrors.None, [], null, null, null, null));
        };

        after.Should().NotThrow();
        rig.Backend.Calls.Should().BeEmpty();
    }

    private static string Printable(string text) =>
        string.Concat(text.Select(character => char.IsSurrogate(character) ? $"<{(int)character:X4}>" : character.ToString()));

    private sealed class Rig : IAsyncDisposable
    {
        private int disposed;

        public Rig() => Reports = new PoolTlsReports(InstanceId, new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), Backend), Time, Logs.CreateLogger("reports"));

        public Guid InstanceId { get; } = Guid.NewGuid();

        public EgressBackend Backend { get; } = new();

        public RecordingLoggerFactory Logs { get; } = new();

        public ObservedTimeProvider Time { get; } = new();

        public PoolTlsReports Reports { get; }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                await Reports.DisposeAsync();
            }
        }
    }
}

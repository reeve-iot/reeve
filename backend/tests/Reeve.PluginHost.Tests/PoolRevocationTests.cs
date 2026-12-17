using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolRevocationTests
{
    [Fact]
    public async Task A_revoked_token_reported_many_times_arms_the_exit_once_cancels_the_run_once_and_keeps_the_first_code()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, TextWriter.Null);
        using var run = new CancellationTokenSource();
        var cancellations = 0;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = run.Token.Register(() =>
        {
            Interlocked.Increment(ref cancellations);
            cancelled.TrySetResult();
        });
        var revocation = new PoolRevocation(bound, run, NullLogger.Instance);

        revocation.Request(PoolHostExitCodes.TokenRevoked);
        revocation.Request(PoolHostExitCodes.TokenRevoked);
        revocation.Request(PoolHostExitCodes.Failed);
        time.Advance(PoolDeadlines.SessionEndExit);
        time.Advance(PoolDeadlines.SessionEndExit);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(60));
        exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
        Volatile.Read(ref cancellations).Should().Be(1);
        revocation.ExitCode.Should().Be(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public void A_revocation_raises_the_code_a_session_end_has_armed_so_the_backstop_and_the_normal_path_agree()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, TextWriter.Null);
        using var run = new CancellationTokenSource();
        var revocation = new PoolRevocation(bound, run, NullLogger.Instance);

        bound.Arm(PoolHostExitCodes.SessionLost);
        revocation.Request(PoolHostExitCodes.TokenRevoked);
        time.Advance(PoolDeadlines.SessionEndExit);

        exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
        revocation.Resolve(PoolHostExitCodes.SessionLost).Should().Be(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public void The_exit_waits_for_the_teardown_bound_so_the_run_can_end_by_itself_first()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, TextWriter.Null);
        using var run = new CancellationTokenSource();

        new PoolRevocation(bound, run, NullLogger.Instance).Request(PoolHostExitCodes.TokenRevoked);
        time.Advance(PoolDeadlines.SessionEndExit - TimeSpan.FromMilliseconds(1));

        exits.Should().BeEmpty();
        run.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void A_revocation_decides_the_exit_code_over_the_one_of_the_session_and_nothing_else_does()
    {
        using var bound = new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null);
        using var run = new CancellationTokenSource();
        var revocation = new PoolRevocation(bound, run, NullLogger.Instance);

        revocation.Resolve(PoolHostExitCodes.SessionLost).Should().Be(PoolHostExitCodes.SessionLost);
        revocation.Request(PoolHostExitCodes.TokenRevoked);

        revocation.Resolve(PoolHostExitCodes.Ok).Should().Be(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public void A_revocation_requested_after_the_session_gave_its_code_still_decides_the_exit_code_and_logs_one_error()
    {
        using var bound = new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null);
        using var run = new CancellationTokenSource();
        var logs = new RecordingLoggerFactory();
        var revocation = new PoolRevocation(bound, run, logs.CreateLogger("revocation"));
        var sessionCode = PoolHostExitCodes.Ok;

        revocation.Request(PoolHostExitCodes.TokenRevoked);
        revocation.Request(PoolHostExitCodes.TokenRevoked);

        revocation.Resolve(sessionCode).Should().Be(PoolHostExitCodes.TokenRevoked);
        var errors = logs.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        errors.Should().ContainSingle().Which.Message.Should().Contain("refused the pool's token").And.Contain("exit code 5");
    }

    [Fact]
    public async Task Every_call_the_backend_refuses_with_401_leads_to_one_exit_even_the_update_of_a_graceful_stop()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, TextWriter.Null);
        using var run = new CancellationTokenSource();
        var revocation = new PoolRevocation(bound, run, NullLogger.Instance);
        using var http = new HttpClient(new AnsweringHandler(HttpStatusCode.Unauthorized));
        var backend = new PoolBackendClient(http, new Uri("https://backend.example"), "rpt_token", revocation.Request);
        var table = new HttpMembershipTable(backend);

        var first = () => table.ReadAllAsync(CancellationToken.None);
        var stopping = () => backend.PostAsync(PoolClusterRoutes.MembershipUpdate, CancellationToken.None);

        await first.Should().ThrowAsync<PoolTokenRevokedException>();
        await stopping.Should().ThrowAsync<PoolTokenRevokedException>();
        time.Advance(PoolDeadlines.SessionEndExit);

        exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
    }

    private sealed class AnsweringHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(string.Empty) });
    }
}

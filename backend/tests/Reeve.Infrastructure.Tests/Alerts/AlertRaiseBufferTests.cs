using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;

namespace Reeve.Infrastructure.Tests.Alerts;

public sealed class AlertRaiseBufferTests
{
    [Fact]
    public async Task Raises_for_a_fingerprint_merge_into_the_newest_payload_the_highest_severity_and_the_total_delta()
    {
        var buffer = NewBuffer();
        var latest = Request("a", "latest", IssueSeverity.Warning);
        buffer.Add(Request("a", "first", IssueSeverity.Critical), 2);
        buffer.Add(latest, 3);
        var written = new List<(AlertRaiseRequest Request, int Delta)>();

        var flushed = await buffer.FlushAsync((request, delta, _) =>
        {
            written.Add((request, delta));
            return Task.CompletedTask;
        }, CancellationToken.None);

        flushed.Should().Be(1);
        var (request, delta) = written.Should().ContainSingle().Subject;
        (request.Payload.Message, request.Severity, delta).Should().Be(("latest", IssueSeverity.Critical, 5));
    }

    [Fact]
    public async Task A_transient_failure_is_kept_for_the_next_flush_and_does_not_block_other_fingerprints()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("one", "one"), 2);
        buffer.Add(Request("two", "two"), 1);
        var written = new List<string>();
        var failedOnce = false;

        var failing = () => buffer.FlushAsync((request, _, _) =>
        {
            if (!failedOnce)
            {
                failedOnce = true;
                throw new TimeoutException("write failed");
            }

            written.Add(request.Payload.Message);
            return Task.CompletedTask;
        }, CancellationToken.None);

        await failing.Should().ThrowAsync<AggregateException>();
        written.Should().HaveCount(1);
        var retried = new List<string>();
        await buffer.FlushAsync((request, _, _) =>
        {
            retried.Add(request.Payload.Message);
            return Task.CompletedTask;
        }, CancellationToken.None);
        retried.Should().HaveCount(1);
        written.Concat(retried).Should().BeEquivalentTo("one", "two");
    }

    [Fact]
    public async Task A_raise_buffered_while_a_write_fails_keeps_its_payload_and_adds_the_failed_delta()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("a", "old"), 2);
        var failing = () => buffer.FlushAsync((_, _, _) =>
        {
            buffer.Add(Request("a", "new"), 1);
            throw new TimeoutException("write failed");
        }, CancellationToken.None);
        await failing.Should().ThrowAsync<AggregateException>();
        var written = new List<(string Message, int Delta)>();

        await buffer.FlushAsync((request, delta, _) =>
        {
            written.Add((request.Payload.Message, delta));
            return Task.CompletedTask;
        }, CancellationToken.None);

        written.Should().Equal(("new", 3));
    }

    [Fact]
    public async Task A_failed_write_keeps_the_highest_severity_of_the_failed_and_the_newer_raise()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("a", "old", IssueSeverity.Critical), 1);
        var failing = () => buffer.FlushAsync((_, _, _) =>
        {
            buffer.Add(Request("a", "new", IssueSeverity.Warning), 1);
            throw new TimeoutException("write failed");
        }, CancellationToken.None);
        await failing.Should().ThrowAsync<AggregateException>();
        AlertRaiseRequest? written = null;

        await buffer.FlushAsync((request, _, _) =>
        {
            written = request;
            return Task.CompletedTask;
        }, CancellationToken.None);

        (written!.Payload.Message, written.Severity).Should().Be(("new", IssueSeverity.Critical));
    }

    [Fact]
    public async Task A_permanently_refused_raise_is_dropped_once_and_does_not_fail_the_flush()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("bad", "bad"), 1);
        buffer.Add(Request("good", "good"), 1);
        var attempts = new List<string>();

        var flushed = await buffer.FlushAsync((request, _, _) =>
        {
            attempts.Add(request.Payload.Message);
            if (request.Payload.Message == "bad") throw new DbUpdateException("too long", new PostgresException("too long", "ERROR", "ERROR", "22001"));
            return Task.CompletedTask;
        }, CancellationToken.None);

        flushed.Should().Be(1);
        await buffer.FlushAsync((request, _, _) =>
        {
            attempts.Add(request.Payload.Message);
            return Task.CompletedTask;
        }, CancellationToken.None);
        attempts.Should().BeEquivalentTo("bad", "good");
    }

    [Theory]
    [InlineData("08006", false)]
    [InlineData("40001", false)]
    [InlineData("40P01", false)]
    [InlineData("57014", false)]
    [InlineData("23505", false)]
    [InlineData("22001", true)]
    [InlineData("22P02", true)]
    [InlineData("23502", true)]
    [InlineData("23503", true)]
    [InlineData("23514", true)]
    public void A_database_error_is_permanent_only_when_a_retry_would_fail_the_same_way(string sqlState, bool permanent)
    {
        var wrapped = new DbUpdateException("save", new PostgresException("db", "ERROR", "ERROR", sqlState));

        AlertRaiseBuffer.IsPermanentFailure(wrapped).Should().Be(permanent);
    }

    [Fact]
    public void A_rejected_argument_is_permanent_and_a_timeout_or_lost_race_is_not()
    {
        AlertRaiseBuffer.IsPermanentFailure(new ArgumentOutOfRangeException("x")).Should().BeTrue();
        AlertRaiseBuffer.IsPermanentFailure(new TimeoutException()).Should().BeFalse();
        AlertRaiseBuffer.IsPermanentFailure(new DbUpdateConcurrencyException()).Should().BeFalse();
    }

    [Fact]
    public async Task A_transient_failure_is_retried_a_bounded_number_of_times_then_dropped()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("a", "a"), 1);
        var writes = 0;
        Task Failing(AlertRaiseRequest request, int delta, CancellationToken token)
        {
            writes++;
            throw new TimeoutException("down");
        }

        for (var i = 0; i < AlertRaiseBuffer.MaxAttempts * 2; i++)
        {
            try { await buffer.FlushAsync(Failing, CancellationToken.None); }
            catch (AggregateException) { }
        }

        writes.Should().Be(AlertRaiseBuffer.MaxAttempts);
    }

    [Fact]
    public async Task A_cancelled_write_is_kept_without_using_up_an_attempt()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("a", "a"), 1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        for (var i = 0; i < AlertRaiseBuffer.MaxAttempts * 2; i++)
        {
            var cancelling = () => buffer.FlushAsync((_, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }, cancelled.Token);
            await cancelling.Should().ThrowAsync<OperationCanceledException>();
        }

        var written = 0;
        await buffer.FlushAsync((_, _, _) => { written++; return Task.CompletedTask; }, CancellationToken.None);
        written.Should().Be(1);
    }

    [Fact]
    public async Task Flushing_one_fingerprint_writes_only_that_fingerprint()
    {
        var buffer = NewBuffer();
        var target = Request("target", "target");
        buffer.Add(target, 2);
        buffer.Add(Request("other", "other"), 1);
        var written = new List<string>();

        await buffer.FlushFingerprintAsync(target.Fingerprint.Hash, (request, _, _) =>
        {
            written.Add(request.Payload.Message);
            return Task.CompletedTask;
        }, CancellationToken.None);

        written.Should().Equal("target");
        (await buffer.FlushAsync((request, _, _) => { written.Add(request.Payload.Message); return Task.CompletedTask; }, CancellationToken.None)).Should().Be(1);
        written.Should().Equal("target", "other");
    }

    [Fact]
    public async Task Flushing_one_fingerprint_is_not_failed_by_another_fingerprints_broken_raise()
    {
        var buffer = NewBuffer();
        var target = Request("target", "target");
        buffer.Add(target, 1);
        buffer.Add(Request("broken", "broken"), 1);

        var flush = () => buffer.FlushFingerprintAsync(target.Fingerprint.Hash, (request, _, _) =>
            request.Payload.Message == "broken" ? throw new TimeoutException("down") : Task.CompletedTask, CancellationToken.None);

        await flush.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Flushing_one_fingerprint_surfaces_its_own_transient_failure_and_keeps_the_raise()
    {
        var buffer = NewBuffer();
        var target = Request("target", "target");
        buffer.Add(target, 3);

        var flush = () => buffer.FlushFingerprintAsync(target.Fingerprint.Hash, (_, _, _) => throw new TimeoutException("down"), CancellationToken.None);
        await flush.Should().ThrowAsync<TimeoutException>();

        var written = new List<int>();
        await buffer.FlushFingerprintAsync(target.Fingerprint.Hash, (_, delta, _) => { written.Add(delta); return Task.CompletedTask; }, CancellationToken.None);
        written.Should().Equal(3);
    }

    [Fact]
    public async Task Flushing_one_fingerprint_proceeds_when_its_own_raise_is_permanently_refused()
    {
        var buffer = NewBuffer();
        var target = Request("target", "target");
        buffer.Add(target, 1);

        var flush = () => buffer.FlushFingerprintAsync(target.Fingerprint.Hash,
            (_, _, _) => throw new DbUpdateException("bad", new PostgresException("bad", "ERROR", "ERROR", "22P02")), CancellationToken.None);

        await flush.Should().NotThrowAsync();
        (await buffer.FlushAsync((_, _, _) => Task.CompletedTask, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task Flushing_one_fingerprint_waits_for_a_flush_that_is_already_writing_it()
    {
        var buffer = NewBuffer();
        var target = Request("target", "target");
        buffer.Add(target, 1);
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var background = buffer.FlushAsync(async (_, _, _) =>
        {
            started.SetResult();
            await release.Task;
        }, CancellationToken.None);
        await started.Task;

        var explicitFlush = buffer.FlushFingerprintAsync(target.Fingerprint.Hash, (_, _, _) => Task.CompletedTask, CancellationToken.None);
        explicitFlush.IsCompleted.Should().BeFalse();

        release.SetResult();
        await background;
        await explicitFlush;
    }

    [Fact]
    public async Task Flushing_an_unbuffered_fingerprint_waits_for_a_running_flush_but_not_when_the_gate_is_free()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("busy", "busy"), 1);
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var background = buffer.FlushAsync(async (_, _, _) =>
        {
            started.SetResult();
            await release.Task;
        }, CancellationToken.None);
        await started.Task;

        var unrelated = buffer.FlushFingerprintAsync("unrelated", (_, _, _) => Task.CompletedTask, CancellationToken.None);
        unrelated.IsCompleted.Should().BeFalse();
        release.SetResult();
        await background;
        await unrelated;

        var idle = buffer.FlushFingerprintAsync("unrelated", (_, _, _) => throw new InvalidOperationException("nothing to write"), CancellationToken.None);
        idle.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task Raises_arriving_during_failing_writes_do_not_reset_the_attempt_count()
    {
        var buffer = NewBuffer();
        var request = Request("steady", "steady");
        buffer.Add(request, 1);
        var writes = 0;

        for (var i = 0; i < AlertRaiseBuffer.MaxAttempts * 3; i++)
        {
            try
            {
                await buffer.FlushAsync((_, _, _) =>
                {
                    writes++;
                    if (writes < AlertRaiseBuffer.MaxAttempts) buffer.Add(request, 1);
                    throw new TimeoutException("down");
                }, CancellationToken.None);
            }
            catch (AggregateException) { }
        }

        writes.Should().Be(AlertRaiseBuffer.MaxAttempts);
    }

    [Fact]
    public async Task A_write_cancelled_mid_flight_keeps_the_raise_and_uses_no_attempt()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("cancel", "cancel"), 1);

        for (var i = 0; i < AlertRaiseBuffer.MaxAttempts; i++)
        {
            using var cts = new CancellationTokenSource();
            var cancelling = () => buffer.FlushAsync((_, _, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }, cts.Token);
            await cancelling.Should().ThrowAsync<OperationCanceledException>();
        }

        var failedWrites = 0;
        for (var i = 0; i < AlertRaiseBuffer.MaxAttempts - 1; i++)
        {
            try
            {
                await buffer.FlushAsync((_, _, _) =>
                {
                    failedWrites++;
                    throw new TimeoutException("down");
                }, CancellationToken.None);
            }
            catch (AggregateException) { }
        }

        var written = 0;
        await buffer.FlushAsync((_, _, _) => { written++; return Task.CompletedTask; }, CancellationToken.None);
        (failedWrites, written).Should().Be((AlertRaiseBuffer.MaxAttempts - 1, 1));
    }

    [Fact]
    public async Task An_explicit_flush_waiting_for_a_write_that_then_fails_writes_the_restored_raise_itself()
    {
        var buffer = NewBuffer();
        var target = Request("target", "target");
        buffer.Add(target, 2);
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var background = buffer.FlushAsync(async (_, _, _) =>
        {
            started.SetResult();
            await release.Task;
            throw new TimeoutException("down");
        }, CancellationToken.None);
        await started.Task;

        var written = new List<int>();
        var explicitFlush = buffer.FlushFingerprintAsync(target.Fingerprint.Hash, (_, delta, _) => { written.Add(delta); return Task.CompletedTask; }, CancellationToken.None);
        release.SetResult();
        var failedBackground = () => background;
        await failedBackground.Should().ThrowAsync<AggregateException>();
        await explicitFlush;

        written.Should().Equal(2);
    }

    [Fact]
    public async Task A_flush_waits_for_a_flush_already_writing()
    {
        var buffer = NewBuffer();
        buffer.Add(Request("a", "a"), 1);
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var first = buffer.FlushAsync(async (_, _, _) =>
        {
            started.SetResult();
            await release.Task;
        }, CancellationToken.None);
        await started.Task;

        var second = buffer.FlushAsync((_, _, _) => Task.CompletedTask, CancellationToken.None);
        second.IsCompleted.Should().BeFalse();

        release.SetResult();
        await first;
        (await second).Should().Be(0);
    }

    internal static AlertRaiseBuffer NewBuffer() => new(NullLogger<AlertRaiseBuffer>.Instance);

    internal static AlertRaiseRequest Request(string host, string message, IssueSeverity severity = IssueSeverity.Error)
    {
        var kind = AlertKindCatalog.All["tls.certificate_rejected"];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?>
        {
            ["subsystem"] = "mqtt", ["host"] = host, ["issuer"] = "ca"
        });
        return new AlertRaiseRequest(fingerprint, severity, new AlertPayload(message, null, null, null, null), DateTimeOffset.UtcNow);
    }
}

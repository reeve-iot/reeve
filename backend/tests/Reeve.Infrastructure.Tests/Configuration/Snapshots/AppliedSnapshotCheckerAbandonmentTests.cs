using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotCheckerAbandonmentTests : IAsyncDisposable
{
    private const string Stuck = "vault:kv/app#stuck";
    private const string Working = "vault:kv/app#working";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly AppliedSnapshotHarness harness = new();
    private readonly SignalLogger logger = new();
    private AppliedSnapshotChecker? checker;

    public async ValueTask DisposeAsync()
    {
        harness.Resolver.Unstick();
        if (checker is not null) await checker.StopAsync(CancellationToken.None);
        harness.Dispose();
    }

    private async Task BootAsync(string reference)
    {
        harness.Declare($$"""{ "Name": "a", "Token_REF": "{{reference}}" }""");
        harness.Boot();
        await harness.ValidateAsync();
        harness.Resolver.Values[Working] = "secret-value";
        harness.Resolver.Values[Stuck] = "secret-value";
    }

    private async Task StartCheckerAsync()
    {
        checker = new AppliedSnapshotChecker([harness.Declaration], harness.Schedule, harness.Time, logger);
        await checker.StartAsync(CancellationToken.None);
    }

    private async Task AbandonAsync()
    {
        (await harness.Resolver.Entered.WaitAsync(Guard)).Should().BeTrue();
        harness.Time.Advance(harness.Schedule.Budget + AppliedSnapshotCheckSchedule.AbandonGrace);
        await logger.Seen("was abandoned");
    }

    private DeclaredSnapshotStatus Status() => harness.Declarations.Current().Single();

    [Fact]
    public async Task A_check_that_is_abandoned_leaves_the_declaration_not_checked_instead_of_the_result_of_the_check_before()
    {
        await BootAsync(Stuck);
        await harness.CheckAsync();
        Status().Sha.Should().NotBeNull("the first check resolved the reference");
        harness.Resolver.Stuck.Add(Stuck);
        await StartCheckerAsync();
        await AbandonAsync();

        var status = Status();

        status.Sha.Should().BeNull("a result that no check stands behind any more is not used");
        status.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_changed_declaration_is_checked_while_an_abandoned_check_of_the_old_one_still_runs()
    {
        harness.Resolver.Stuck.Add(Stuck);
        await BootAsync(Stuck);
        await StartCheckerAsync();
        await AbandonAsync();
        harness.Declare($$"""{ "Name": "b", "Token_REF": "{{Working}}" }""");

        harness.Poll();

        (await harness.Resolver.Resolved.WaitAsync(Guard)).Should().BeTrue("the changed declaration gets its own check");
        await UntilAsync(() => Status().Sha is not null);
        Status().Sha.Should().Be(harness.Declaration.Candidate!.Sha);
    }

    [Fact]
    public async Task A_check_that_ends_after_a_newer_check_of_the_changed_declaration_does_not_replace_its_result()
    {
        harness.Resolver.Stuck.Add(Stuck);
        await BootAsync(Stuck);
        var older = harness.Declaration.CheckAsync(CancellationToken.None, CancellationToken.None, CancellationToken.None);
        (await harness.Resolver.Entered.WaitAsync(Guard)).Should().BeTrue();
        harness.Declare($$"""{ "Name": "b", "Token_REF": "{{Working}}" }""");
        harness.Poll();
        await harness.Declaration.CheckAsync(CancellationToken.None, CancellationToken.None, CancellationToken.None);
        var newer = Status();
        newer.Sha.Should().Be(harness.Declaration.Candidate!.Sha);

        harness.Resolver.Unstick();
        await older.WaitAsync(Guard);

        Status().Should().Be(newer);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(Guard);
        while (!condition())
        {
            bound.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private sealed class SignalLogger : ILogger<AppliedSnapshotChecker>
    {
        private readonly List<(string Message, TaskCompletionSource Signal)> waiting = [];
        private readonly List<string> lines = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            lock (waiting)
            {
                lines.Add(line);
                foreach (var (message, signal) in waiting.Where(item => line.Contains(item.Message, StringComparison.Ordinal))) signal.TrySetResult();
            }
        }

        public async Task Seen(string message)
        {
            TaskCompletionSource signal;
            lock (waiting)
            {
                signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (lines.Any(line => line.Contains(message, StringComparison.Ordinal))) signal.SetResult();
                else waiting.Add((message, signal));
            }

            await signal.Task.WaitAsync(Guard);
        }
    }
}

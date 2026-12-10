using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolLogForwarderTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Entries_arrive_with_level_event_id_message_and_exception_text()
    {
        await using var rig = await PoolRig.StartAsync();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);

        services.Logger.LogWarning(new EventId(42, "Named"), new InvalidOperationException("broken"), "Value {Value} failed", 7);
        await rig.WaitForAsync<LogBatch>(1);

        var entry = rig.Recorded<LogBatch>().Single().Entries.Single();
        entry.Level.Should().Be((int)LogLevel.Warning);
        entry.EventId.Should().Be(42);
        entry.EventName.Should().Be("Named");
        entry.Message.Should().Be("Value 7 failed");
        entry.Exception.Should().Contain("InvalidOperationException").And.Contain("broken");
    }

    [Fact]
    public async Task Every_batch_is_sent_with_the_binding_of_the_copy()
    {
        var caller = new ScriptedPoolCaller();
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, [], null, 10_000, null));
        await using var services = TestIdentity.Services(request, caller, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        services.Logger.LogWarning("first");
        var call = await caller.WaitForCallAsync(BaselineTargets.Log);

        call.Options.Binding.Should().Be(request.BindingId);
    }

    [Fact]
    public async Task An_entry_at_an_undefined_level_or_at_none_is_not_sent_and_the_entries_beside_it_are()
    {
        await using var rig = await PoolRig.StartAsync();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);

        services.Logger.Log((LogLevel)42, "undefined");
        services.Logger.Log((LogLevel)(-1), "negative");
        services.Logger.Log(LogLevel.None, "none");
        services.Logger.LogWarning("kept");
        await rig.WaitForLogAsync("kept");

        services.Logger.IsEnabled((LogLevel)42).Should().BeFalse();
        services.Logger.IsEnabled(LogLevel.None).Should().BeFalse();
        rig.LogMessages().Should().Equal("kept");
    }

    [Fact]
    public async Task Entries_below_the_minimum_level_are_not_sent()
    {
        await using var rig = await PoolRig.StartAsync();
        var request = rig.CreateRequest(Guid.NewGuid()).With(grant => grant with { MinimumLogLevel = (int)LogLevel.Warning });
        await using var services = TestIdentity.Services(request, rig.Caller, rig.HostTime, rig.Logs);

        services.Logger.IsEnabled(LogLevel.Information).Should().BeFalse();
        services.Logger.IsEnabled(LogLevel.Warning).Should().BeTrue();
        services.Logger.LogInformation("quiet");
        services.Logger.LogError("loud");
        await rig.WaitForLogAsync("loud");

        rig.LogMessages().Should().Equal("loud");
    }

    [Fact]
    public async Task A_flood_drops_the_oldest_entries_and_reports_the_count()
    {
        const int Entries = 2000;
        await using var rig = await PoolRig.StartAsync();
        var hold = rig.HoldLogs();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);

        for (var number = 1; number <= Entries; number++)
        {
            if (services.Logger.IsEnabled(LogLevel.Information))
            {
                services.Logger.LogInformation("entry {Number}", number);
            }
        }

        await hold.Entered.WaitAsync(HangGuard);
        hold.Release();
        await rig.WaitUntilAsync(() => Accounted(rig) == Entries);

        var batches = rig.Recorded<LogBatch>();
        batches.Skip(1).Sum(batch => batch.Entries.Count).Should().BeLessThanOrEqualTo(1024);
        batches.Should().OnlyContain(batch => batch.Entries.Count <= 100);
        batches.Sum(batch => batch.Dropped).Should().BeGreaterThan(0);
        batches.SelectMany(batch => batch.Entries).Select(entry => entry.Message).Last().Should().Be("entry 2000");
    }

    [Fact]
    public async Task Pending_entries_are_flushed_when_the_instance_is_disposed()
    {
        await using var rig = await PoolRig.StartAsync();
        var hold = rig.HoldLogs();
        var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);

        for (var number = 1; number <= 5; number++)
        {
            if (services.Logger.IsEnabled(LogLevel.Information))
            {
                services.Logger.LogInformation("entry {Number}", number);
            }
        }

        await hold.Entered.WaitAsync(HangGuard);
        var disposing = services.DisposeAsync().AsTask();
        hold.Release();
        await disposing.WaitAsync(HangGuard);

        rig.LogMessages().Should().Equal("entry 1", "entry 2", "entry 3", "entry 4", "entry 5");
    }

    [Fact]
    public async Task An_entry_larger_than_a_frame_is_cut_and_the_next_entry_still_arrives()
    {
        await using var rig = await PoolRig.StartAsync();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);

        services.Logger.LogError(new InvalidOperationException(new string('x', 2 * 1024 * 1024)), "{Text}", new string('m', 2 * 1024 * 1024));
        services.Logger.LogInformation("after");
        await rig.WaitForLogAsync("after");

        var first = rig.Recorded<LogBatch>().SelectMany(batch => batch.Entries).First();
        first.Message.Length.Should().Be(PoolLogForwarder.MaxTextLength);
        first.Exception!.Length.Should().Be(PoolLogForwarder.MaxTextLength);
    }

    [Fact]
    public async Task An_event_name_longer_than_the_limit_is_forwarded_cut()
    {
        await using var rig = await PoolRig.StartAsync();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);

        services.Logger.LogInformation(new EventId(7, new string('n', 2 * 1024 * 1024)), "named");
        await rig.WaitForLogAsync("named");

        rig.Recorded<LogBatch>().SelectMany(batch => batch.Entries).Single().EventName!.Length.Should().Be(PoolLogForwarder.MaxEventNameLength);
    }

    [Fact]
    public async Task A_hundred_entries_with_huge_event_names_stay_within_the_batch_limit_and_fit_in_frames()
    {
        await using var rig = await PoolRig.StartAsync();
        var hold = rig.HoldLogs();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);
        var name = new string('n', 2 * 1024 * 1024);

        services.Logger.LogInformation("first");
        await hold.Entered.WaitAsync(HangGuard);
        for (var number = 0; number < 100; number++)
        {
            if (services.Logger.IsEnabled(LogLevel.Information))
            {
                services.Logger.LogInformation(new EventId(number, name), "entry {Number}", number);
            }
        }

        hold.Release();
        await rig.WaitUntilAsync(() => Accounted(rig) == 101);

        var batches = rig.Recorded<LogBatch>();
        batches.Select(batch => JsonSerializer.SerializeToUtf8Bytes(batch, PoolPluginJson.Default.LogBatch).Length)
            .Should().OnlyContain(length => length < 1024 * 1024);
        batches.Select(batch => batch.Entries.Sum(entry => entry.Message.Length + (entry.Exception?.Length ?? 0) + (entry.EventName?.Length ?? 0)))
            .Should().OnlyContain(characters => characters <= PoolLogForwarder.MaxBatchCharacters);
        batches.Sum(batch => batch.Entries.Count).Should().Be(101);
    }

    [Fact]
    public async Task A_hundred_entries_of_maximal_text_always_fit_in_frames()
    {
        await using var rig = await PoolRig.StartAsync();
        var hold = rig.HoldLogs();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);
        var text = new string('\u00e9', PoolLogForwarder.MaxTextLength);

        services.Logger.LogInformation("first");
        await hold.Entered.WaitAsync(HangGuard);
        for (var number = 0; number < 100; number++)
        {
            services.Logger.LogError(new InvalidOperationException(text), "{Text}", text);
        }

        hold.Release();
        await rig.WaitUntilAsync(() => Accounted(rig) == 101);

        var batches = rig.Recorded<LogBatch>();
        batches.Select(batch => JsonSerializer.SerializeToUtf8Bytes(batch, PoolPluginJson.Default.LogBatch).Length)
            .Should().OnlyContain(length => length < 1024 * 1024);
        batches.Sum(batch => batch.Entries.Count).Should().Be(101);
    }

    [Fact]
    public async Task A_batch_that_fails_unexpectedly_is_counted_as_dropped_and_later_entries_still_arrive()
    {
        await using var rig = await PoolRig.StartAsync();
        var caller = new FailingOnceCaller(rig.Caller);
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), caller, rig.HostTime, rig.Logs);

        services.Logger.LogInformation("lost");
        await caller.Failed.WaitAsync(HangGuard);
        services.Logger.LogInformation("kept");
        await rig.WaitForLogAsync("kept");

        rig.Recorded<LogBatch>().Sum(batch => batch.Dropped).Should().Be(1);
    }

    private sealed class FailingOnceCaller(IPoolCaller inner) : IPoolCaller
    {
        private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        public Task Failed => failed.Task;

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                failed.SetResult();
                throw new InvalidOperationException("the frame did not fit");
            }

            return inner.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken);
        }
    }

    private static int Accounted(PoolRig rig) =>
        rig.Recorded<LogBatch>().Sum(batch => batch.Entries.Count + batch.Dropped);
}

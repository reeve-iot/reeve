using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AwesomeAssertions;

namespace Reeve.Failure.IntegrationTests;

public sealed class FailureScenarios(FailureStack stack, ITestOutputHelper output) : IClassFixture<FailureStack>
{
    private const string Page = "/api/devices";
    private const string Readiness = "/health/ready";
    private const string OneBackend = "backend";
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Outage = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan EvictedWithin = TimeSpan.FromSeconds(150);

    [Fact]
    public Task Crash_of_each_backend_in_turn() => RunAsync(
        "the other backends answer in place of a crashed one at once and go on with its schedules within a minute",
        async report =>
        {
            var begin = DateTimeOffset.UtcNow;
            var lastCrash = begin;
            await using var visits = new PageVisits(report, stack.Household.Client, Page, Readiness);
            foreach (var backend in ComposeStack.Backends.Keys)
            {
                lastCrash = DateTimeOffset.UtcNow;
                await stack.Compose.KillAsync(backend);
                await report.WaitFor($"{backend} killed, the open page shows a switch change", TimeSpan.FromSeconds(30), stack.SwitchReactsAsync);
                await stack.Compose.StartAsync(backend);
                await stack.BackendReadyAsync(report, backend);
            }

            await stack.AutomationRunsAsync(report, "the automation runs after the last crash", lastCrash, 2 * Minute);

            await visits.EndAsync();
            visits.Failures.Should().BeEmpty();

            var pause = LongestPause([begin, .. await stack.Household.AutomationRunsAsync(begin, CancellationToken.None)]);
            report.Report($"longest pause of the automation: {pause.TotalMinutes:F0} min (limit 2 min)");
            pause.Should().BeLessThanOrEqualTo(2 * Minute);
        });

    [Fact]
    public Task PowerCut_of_each_backend_in_turn() => RunAsync(
        "the other backends take over the work of an unreachable one",
        async report =>
        {
            foreach (var backend in ComposeStack.Backends.Keys)
            {
                var cut = DateTimeOffset.UtcNow;
                await stack.Compose.CutNetworkAsync(backend);
                await using var visits = new PageVisits(report, stack.Household.Client, Page, Readiness);
                try
                {
                    await stack.Compose.KillAsync(backend);
                    await stack.AutomationRunsAsync(report, $"{backend} cut off, the automation runs again", cut, TimeSpan.FromSeconds(90));
                }
                finally
                {
                    await stack.Compose.RestoreNetworkAsync(backend);
                    await stack.Compose.StartAsync(backend);
                }

                await stack.BackendReadyAsync(report, backend);
                await visits.EndAsync();
                visits.Failures.Should().BeEmpty();
                visits.Slowest.Should().BeLessThan(TimeSpan.FromSeconds(5));
            }
        });

    [Fact]
    public Task PoolKilled_and_started_again() => RunAsync(
        "plugins run again by themselves after their pool restarts",
        async report =>
        {
            var before = await BackendStartTimesAsync();
            await stack.Compose.KillAsync(ComposeStack.Pool);
            await stack.Compose.StartAsync(ComposeStack.Pool);
            await report.WaitFor("pool killed, the switch reacts to a command", TimeSpan.FromSeconds(60), stack.SwitchReactsAsync);
            (await BackendStartTimesAsync()).Should().BeEquivalentTo(before, "no backend restarts");
        });

    [Fact]
    public Task DatabaseAway_for_45_seconds() => RunAsync(
        "backends stay ready, keep live connections and refuse a save in plain words while the database is away",
        async report =>
        {
            var before = await stack.Compose.StartTimesAsync();
            var interruptions = stack.LiveInterruptions;
            await using var readiness = new PageVisits(
                report, stack.Household.Client, [.. ComposeStack.Backends.Values.Select(backend => $"{backend.AbsoluteUri.TrimEnd('/')}{Readiness}")]);
            var away = Stopwatch.StartNew();
            await stack.Compose.PauseAsync(ComposeStack.Database);
            try
            {
                await report.WaitFor("a save is refused in plain words", TimeSpan.FromSeconds(60), async cancellationToken =>
                {
                    using var answer = await stack.Household.SaveRoomAsync(cancellationToken);
                    var text = await answer.Content.ReadAsStringAsync(cancellationToken);
                    report.Report($"the save answered {(int)answer.StatusCode}: {text}");
                    answer.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                    JsonNode.Parse(text)!["title"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
                    return true;
                });
                await report.WaitFor("the database was away", 2 * Outage, _ => Task.FromResult(away.Elapsed >= Outage));
            }
            finally
            {
                await stack.Compose.ResumeAsync(ComposeStack.Database);
            }

            await report.WaitFor("a save works again", TimeSpan.FromSeconds(30), async cancellationToken =>
            {
                using var answer = await stack.Household.SaveRoomAsync(cancellationToken);
                return answer.IsSuccessStatusCode;
            });

            await readiness.EndAsync();
            report.Report($"the live connection broke {stack.LiveInterruptions - interruptions} times");
            readiness.Failures.Should().BeEmpty();
            stack.LiveInterruptions.Should().Be(interruptions);
            (await stack.Compose.StartTimesAsync()).Should().BeEquivalentTo(before, "no container restarts");
        });

    [Fact]
    public Task DatabaseLost_by_each_backend_in_turn() => RunAsync(
        "the other backends take over the schedules of a backend that alone lost the database, and it comes back by itself",
        async report =>
        {
            foreach (var backend in ComposeStack.Backends.Keys)
            {
                var before = await stack.Compose.StartTimeAsync(backend);
                var cut = DateTimeOffset.UtcNow;
                var away = Stopwatch.StartNew();
                await stack.Compose.CutFromDatabaseAsync(backend);
                try
                {
                    await report.WaitFor($"{backend} was without the database", 2 * EvictedWithin, _ => Task.FromResult(away.Elapsed >= EvictedWithin));
                    await stack.AutomationRunsAsync(report, $"{backend} left, the automation runs", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(90));
                }
                finally
                {
                    await stack.Compose.ReconnectToDatabaseAsync(backend);
                }

                await report.WaitFor(
                    $"{backend} reached the database again and restarted", 2 * Minute, async _ => await stack.Compose.StartTimeAsync(backend) != before);
                await stack.BackendReadyAsync(report, backend);
                await report.WaitFor($"{backend} is back, the switch reacts", 2 * Minute, stack.SwitchReactsAsync);
                var pause = LongestPause([cut, .. await stack.Household.AutomationRunsAsync(cut, CancellationToken.None)]);
                report.Report($"{backend}: longest pause of the automation: {pause.TotalMinutes:F0} min (limit 5 min)");
                pause.Should().BeLessThanOrEqualTo(5 * Minute);
            }
        });

    [Fact]
    public Task OneBox_killed_and_updated() => RunAsync(
        "a backend that comes back under another address works at once, and a schedule missed meanwhile is caught up or shown as missed",
        async report =>
        {
            await stack.Compose.StopAsync([.. ComposeStack.Backends.Keys.Where(backend => backend != OneBackend)]);
            await report.WaitFor("one backend left, the switch reacts", 5 * Minute, stack.SwitchReactsAsync);
            await stack.AutomationRunsAsync(report, "one backend left, the automation runs", DateTimeOffset.UtcNow, 5 * Minute);

            await SecondOfTheMinuteAsync(report, 15);
            var oldAddress = await stack.Compose.AddressAsync(OneBackend);
            var crash = DateTimeOffset.UtcNow;
            var sinceCrash = Stopwatch.StartNew();
            await stack.Compose.KillAsync(OneBackend);
            await stack.Compose.DeleteAsync(OneBackend);
            await using var occupied = await stack.Compose.OccupyFreedAddressesAsync();
            await stack.Compose.RecreateAsync(OneBackend);
            (await stack.Compose.AddressAsync(OneBackend)).Should().NotBe(oldAddress);
            await Task.WhenAll(
                PageAnswersAsync(report, "crashed, the page answers", TimeSpan.FromSeconds(60), sinceCrash),
                stack.AutomationRunsAsync(report, "crashed, the automation runs", crash, TimeSpan.FromSeconds(90), sinceCrash));

            await SecondOfTheMinuteAsync(report, 50);
            var update = DateTimeOffset.UtcNow;
            var sinceUpdate = Stopwatch.StartNew();
            await stack.Compose.RecreateAsync(OneBackend);
            await Task.WhenAll(
                PageAnswersAsync(report, "updated, the page answers", TimeSpan.FromSeconds(90), sinceUpdate),
                stack.AutomationRunsAsync(report, "updated, the automation runs", update, TimeSpan.FromSeconds(90), sinceUpdate));
            await report.WaitFor("every minute since the update has a run", TimeSpan.FromSeconds(90), async cancellationToken =>
            {
                var runs = await stack.Household.AutomationRunsAsync(update, cancellationToken);
                return runs.Count > 0 && runs.Count >= MinutesBetween(update, DateTimeOffset.UtcNow);
            });
        });

    private static TimeSpan LongestPause(IReadOnlyList<DateTimeOffset> runs) =>
        runs.Zip(runs.Skip(1), (earlier, later) => MinutesBetween(earlier, later) * Minute).Max();

    private static long MinutesBetween(DateTimeOffset earlier, DateTimeOffset later) =>
        later.UtcTicks / TimeSpan.TicksPerMinute - earlier.UtcTicks / TimeSpan.TicksPerMinute;

    private static Task SecondOfTheMinuteAsync(Scenario report, int second) =>
        report.WaitFor($"second {second} of a minute", 2 * Minute, _ => Task.FromResult(DateTimeOffset.UtcNow.Second == second));

    private Task RunAsync(string needs, Func<Scenario, Task> scenario, [CallerMemberName] string name = "") =>
        stack.RunAsync(name, needs, output, scenario);

    private Task PageAnswersAsync(Scenario report, string what, TimeSpan limit, Stopwatch since) =>
        report.WaitFor(what, limit, async cancellationToken =>
        {
            await stack.Household.Client.GetStringAsync(Page, cancellationToken);
            return true;
        }, since);

    private async Task<Dictionary<string, string>> BackendStartTimesAsync() =>
        (await stack.Compose.StartTimesAsync()).Where(container => container.Key.Contains("-backend", StringComparison.Ordinal)).ToDictionary();
}

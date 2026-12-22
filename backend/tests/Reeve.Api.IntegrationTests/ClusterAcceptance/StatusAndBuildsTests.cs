using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.Bootstrap;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Versioning;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed partial class StatusAndBuildsTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ReportStaleAfter = ReplicaRosterReader.ReportStaleAfter;
    private static readonly TimeSpan RowsBound = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan PagePoll = TimeSpan.FromMilliseconds(500);

    private static readonly IReadOnlyDictionary<string, string> LongRejoinBackoff = new Dictionary<string, string>
    {
        ["Cluster:RejoinBackoff"] = "00:10:00",
    };

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        factory.Clock.Reset();
        onA.Dispose();
    }

    [Fact]
    public async Task with_Redis_cut_the_status_page_lists_every_replica_with_its_safe_mode_and_plugin_faults()
    {
        await PrepareAsync("status-redis");
        var (b, c) = await factory.PeersAsync();
        FencedReplica? safe = null;
        Guid? instance = null;
        Exception? failure = null;
        try
        {
            safe = await StartSafeModePeerAsync("st-safe");
            var absent = await factory.CreatePluginInstanceAsync($"acc-absent-{Guid.NewGuid():N}", "Absent plugin");
            instance = absent;
            await factory.PublishPluginInstanceAsync(absent);
            var faulting = new[] { FenceSteps.ReplicaIdOf(factory.Services), b.ReplicaId, c.ReplicaId };
            await PageWhenAsync(page => FaultsOf(page, absent).IsSupersetOf(faulting), "every host reports the instance's fault");

            var cutAt = DateTimeOffset.UtcNow;
            await factory.CutRedisAsync();
            var everyone = faulting.Append(safe.ReplicaId).ToArray();
            var shown = await PageWhenAsync(
                page => everyone.All(id => ReportOf(page, id) > cutAt),
                "every replica's report written after the cut reaches A", ReportStaleAfter);

            var listed = ReplicasOf(shown);
            foreach (var id in everyone)
            {
                listed[id].GetProperty("expectedToReport").GetBoolean().Should().BeTrue($"{id} is live, so its silence would count");
            }

            listed[safe.ReplicaId].GetProperty("safeMode").GetBoolean().Should().BeTrue("the peer booted past its threshold");
            foreach (var id in faulting)
            {
                listed[id].GetProperty("safeMode").GetBoolean().Should().BeFalse($"{id} booted normally");
            }

            FaultsOf(shown, absent).Should().BeEquivalentTo(faulting, "a safe-mode host starts no plugins and records no fault");
            IncompleteOf(shown).Intersect(everyone).Should().BeEmpty("every replica of the history has a fresh report");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                await factory.RestoreFleetAsync(failure);
                if (instance is { } retired)
                {
                    await RetireAsync(retired, failure);
                }
            }
            finally
            {
                await StopAllAsync(failure, safe);
            }
        }
    }

    [Fact]
    public async Task a_fenced_replicas_last_section_stays_readable_until_its_rows_expire_and_it_then_reads_silent()
    {
        await PrepareAsync("status-fenced");
        await factory.PeersAsync();
        FencedReplica? fenced = null;
        Exception? failure = null;
        try
        {
            fenced = await factory.StartReplicaAsync("st-fenced", settings: LongRejoinBackoff);
            var fencedId = fenced.ReplicaId;
            await factory.StallFenceAsync(fenced.Services);
            await Waits.UntilAsync(
                async () => await AcceptanceSupport.MemberStateAsync(factory, fencedId) == "fenced", "the row reads fenced");
            await Waits.UntilAsync(() => LeaseEndedAsync(fencedId, TimeSpan.Zero), "the fenced replica's lease ends", RowsBound);

            var shown = await PageWhenAsync(
                async page => ReportOf(page, fencedId) is { } at && await ReportedAfterLeaseAsync(fencedId, at)
                    && !await LeaseEndedAsync(fencedId, LeaseTtl),
                "a page read before the fenced rows left the library's read shows the section written after its lease ended", LeaseTtl);
            var listed = ReplicasOf(shown)[fencedId];
            listed.GetProperty("bootState").GetString().Should().Be("Running", "a fenced member counts as running");
            listed.GetProperty("safeMode").GetBoolean().Should().BeFalse();
            IncompleteOf(shown).Should().NotContain(fencedId);

            await PageWhenAsync(page => IncompleteOf(page).Contains(fencedId), "the fenced replica reads silent", RowsBound);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await StopAllAsync(failure, fenced);
        }
    }

    [Fact]
    public async Task a_killed_replica_reads_silent_after_45_seconds_and_history_once_its_lease_is_gone()
    {
        await PrepareAsync("status-killed");
        var (b, c) = await factory.PeersAsync();
        FencedReplica? killed = null;
        Exception? failure = null;
        try
        {
            killed = await factory.StartReplicaAsync("st-killed");
            var killedId = killed.ReplicaId;
            await PageWhenAsync(page => ReportOf(page, killedId) is not null, "the replica's first report reaches A");
            factory.Kill(killed.Services);

            DateTimeOffset? lastReport = null;
            await PageWhenAsync(
                page =>
                {
                    if (ReportOf(page, killedId) is { } at && (lastReport is null || at > lastReport))
                    {
                        lastReport = at;
                    }

                    return IncompleteOf(page).Contains(killedId);
                },
                "the killed replica reads silent", RowsBound);
            lastReport.Should().NotBeNull("its last report is still fresh just after the kill");
            (await OlderOnDatabaseThanAsync(lastReport!.Value, ReportStaleAfter)).Should()
                .BeTrue("a report reads fresh until it is older than the staleness bound");
            (await LeaseEndedAsync(killedId, LeaseTtl)).Should().BeFalse("its report's age, not the library's window, made it silent");

            var leaseGone = await PageWhenAsync(
                page => ReplicasOf(page).TryGetValue(killedId, out var row) && row.GetProperty("bootState").GetString() != "Running",
                "the killed replica's lease runs out", RowsBound);
            ReplicasOf(leaseGone)[killedId].GetProperty("expectedToReport").GetBoolean()
                .Should().BeTrue("its boot row was seen live inside the window, and only that row holds it expected now");
            IncompleteOf(leaseGone).Should().Contain(killedId, "an expected replica without a fresh report is missing");

            var live = new[] { FenceSteps.ReplicaIdOf(factory.Services), b.ReplicaId, c.ReplicaId };
            factory.Clock.UtcNow = DateTimeOffset.UtcNow + MissingReplicaWindow + TimeSpan.FromHours(1);
            JsonElement past;
            try
            {
                past = await PageWhenAsync(_ => true, "A answers with the clock past the window");
            }
            finally
            {
                factory.Clock.Reset();
            }

            var listed = ReplicasOf(past);
            listed[killedId].GetProperty("expectedToReport").GetBoolean()
                .Should().BeFalse("a replica last seen live before the window is history");
            IncompleteOf(past).Should().NotContain(killedId, "a history row is never counted missing");
            listed.Should().ContainKeys(live);
            foreach (var id in live)
            {
                listed[id].GetProperty("expectedToReport").GetBoolean().Should().BeTrue($"{id} is live now, whatever the clock");
                ReportedAt(listed[id]).Should().NotBeNull($"{id}'s report is fresh on the database's clock");
            }

            IncompleteOf(past).Intersect(live).Should().BeEmpty("the live replicas still report");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            factory.Clock.Reset();
            if (killed is not null)
            {
                factory.Reconnect(killed.Services);
            }

            await StopAllAsync(failure, killed);
        }
    }

    [Fact]
    public async Task a_replica_on_another_build_splits_the_fleet_and_once_it_stops_the_split_is_gone()
    {
        await PrepareAsync("status-builds");
        var (b, c) = await factory.PeersAsync();
        var hosts = new[] { factory.Services, b.Services, c.Services };
        foreach (var host in hosts)
        {
            await Waits.UntilAsync(async () => await SplitOn(host) is null, "the in-process fleet runs one build");
        }

        var childId = $"acc-build-{Guid.NewGuid():N}";
        var environment = ChildHostEnvironment.Serving(
            factory, childId, Interval(LeaseTtl), (int)AcceptanceSupport.ProcessTimeout.TotalSeconds, out var port);
        var fleet = factory.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;
        environment["Cluster__RetentionInterval"] = Interval(fleet.RetentionInterval);
        environment["Cluster__StabilisationWindow"] = Interval(fleet.StabilisationWindow);
        environment["Cluster__ReconcileTimeout"] = Interval(fleet.ReconcileTimeout!.Value);
        environment["Cluster__RejoinBackoff"] = Interval(fleet.RejoinBackoff);
        var contentRootOfTheFleet = factory.Services.GetRequiredService<IHostEnvironment>().ContentRootPath;
        var child = ChildHost.Start(environment, ["--roll-from-for-testing", "0.0.0"], contentRootOfTheFleet);
        Exception? failure = null;
        try
        {
            (await child.WaitUntilReadyAsync(port, AcceptanceSupport.ProcessTimeout)).Should().BeTrue(child.Log);
            var own = factory.Services.GetRequiredService<IAppVersionProvider>().InformationalVersion;
            var childVersion = await AcceptanceSupport.ScalarAsync<string>(
                factory, "SELECT version FROM reeve_cluster.member WHERE replica_id = @id", ("id", childId));
            childVersion.Should().NotBe(own, "the child's member row carries its own entry assembly's build");

            foreach (var host in hosts)
            {
                HostBuildSplit? split = null;
                await Waits.UntilAsync(
                    async () => (split = await SplitOn(host)) is { IsReadFault: false },
                    "a leased member on another build is a split on every host");
                split!.Description.Should().Contain(childId);
                split.Builds.Should().Contain(group => group.Version == childVersion && group.Replicas == 1);
            }

            await PageOnAsync(
                onA,
                page => Task.FromResult(BoxOf(page, "version") is var box && box.GetProperty("state").GetString() == "Attention"
                    && box.GetProperty("fact").GetString()!.Contains(childVersion!, StringComparison.Ordinal)),
                "A's version box needs attention and names the other build");

            child.Dispose();
            foreach (var host in hosts)
            {
                await Waits.UntilAsync(async () => await SplitOn(host) is null, "the stopped replica leaves the build check", RowsBound);
            }

            await PageOnAsync(
                onA,
                page => Task.FromResult(BoxOf(page, "version").GetProperty("fact").GetString()!.EndsWith("on every replica", StringComparison.Ordinal)),
                "A's version box reads one build again");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            child.Dispose();
            try
            {
                await Waits.UntilAsync(() => NoValidLeaseAsync(childId), "the child's lease runs out", RowsBound);
            }
            catch (Exception leaseFailure) when (failure is not null)
            {
                throw new AggregateException("The child's lease did not run out after the history failed.", failure, leaseFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }

    [Fact]
    public async Task a_replica_restarted_mid_roll_appears_in_the_census_with_its_new_process_id_and_the_roll_proceeds()
    {
        await PrepareAsync("status-roll");
        await factory.PeersAsync();
        FencedReplica? restarted = null;
        Exception? failure = null;
        try
        {
            const int fleet = ClusterAcceptanceFactory.ReplicaCount;
            var id = $"aaa-roll-{Guid.NewGuid():N}";
            var first = new RecordingActivator();
            restarted = await factory.StartReplicaAsync("st-roll", first.Install, replicaId: id);
            var before = ProcessOf(restarted);
            var census = factory.Services.GetRequiredService<IPluginRollCensus>();
            await UntilReportingAsync(
                async note => await CensusOrNullAsync(census, note) is { Count: fleet } members && members.Contains(new RollCensusMember(id, before)),
                "the census counts the whole fleet and lists the head's process");
            await using var scope = factory.Services.CreateAsyncScope();
            var stage = scope.ServiceProvider.GetServices<IStage<WorkloadUpdateStageContext>>().Single(item => item.Id == PluginRollStage.StageId);
            var groupId = $"acc-roll-{Guid.NewGuid():N}";
            var context = new WorkloadUpdateStageContext
            {
                IntentId = Guid.NewGuid(),
                GroupInstanceId = Guid.NewGuid(),
                GroupId = groupId,
                SourceKey = await SeedRollReleaseAsync(groupId, "2.0.0"),
                ToVersion = "2.0.0",
                Workloads = [],
            };
            await RollUntilAsync(stage, context, () => first.Turns > 0, "the roll sends its head a turn");

            await factory.StopReplicaAsync(restarted);
            restarted = null;
            await UntilReportingAsync(
                async note => await CensusOrNullAsync(census, note) is { } members && members.Count == fleet - 1 && !members.Any(member => member.ReplicaId == id),
                "a stopped replica leaves the census");
            await Waits.UntilAsync(
                async () => (await stage.UpAsync(context, CancellationToken.None)).Detail is { } detail
                    && detail.Contains("'s turn", StringComparison.Ordinal)
                    && !detail.Contains(id, StringComparison.Ordinal),
                "the roll moves on to the turn of a replica that is still running, without waiting for the stopped one");
            await PageWhenAsync(
                page => ReplicasOf(page).TryGetValue(id, out var row) && row.GetProperty("bootState").GetString() == "Stopped",
                "A lists the cleanly stopped replica as stopped, not running");

            var second = new RecordingActivator();
            restarted = await factory.StartReplicaAsync("st-roll", second.Install, replicaId: id);
            var after = ProcessOf(restarted);
            after.Should().NotBe(before, "a restart is a new process");
            await UntilReportingAsync(
                async note => (await CensusOrNullAsync(census, note))?.Contains(new RollCensusMember(id, after)) == true,
                "the census lists the restarted replica under its new process id");
            await RollUntilAsync(stage, context, () => second.Turns > 0, "the roll sends the restarted replica its turn");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await StopAllAsync(failure, restarted);
        }
    }

    [Fact]
    public async Task the_status_endpoint_refuses_an_anonymous_caller_and_serves_home_manage_also_from_a_fenced_replica()
    {
        var admin = await PrepareAsync("status-endpoint");
        var (b, c) = await factory.PeersAsync();
        FencedReplica? fenced = null;
        Exception? failure = null;
        try
        {
            fenced = await factory.StartReplicaAsync("st-endpoint", settings: LongRejoinBackoff);
            var fleet = new[] { FenceSteps.ReplicaIdOf(factory.Services), b.ReplicaId, c.ReplicaId, fenced.ReplicaId };
            (await ClusterMembersAsync(onA)).Keys.Should().Contain(fleet);
            AcceptanceIdentity.Set(Guid.Empty);
            using (var anonymous = await onA.GetAsync(ClusterStatusRoute))
            {
                anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            AcceptanceIdentity.Set(admin);
            await factory.StallFenceAsync(fenced.Services);
            await ReplicaPhases.WaitForPhaseAsync(fenced.Services, ReplicaPhase.Fenced, RowsBound);
            var seenByFenced = await ClusterMembersAsync(fenced.Client);
            seenByFenced.Keys.Should().Contain(fleet, "the fenced replica still reads the whole registry");
            seenByFenced[fenced.ReplicaId].Should().Be("fenced");
            AcceptanceIdentity.Set(Guid.Empty);
            using (var anonymous = await fenced.Client.GetAsync(ClusterStatusRoute))
            {
                anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the fence exemption adds no anonymous access");
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            AcceptanceIdentity.Set(admin);
            await StopAllAsync(failure, fenced);
        }
    }

    [Fact]
    public async Task the_skip_command_lists_an_open_skip_and_no_longer_lists_it_once_closed()
    {
        await PrepareAsync("status-skips");
        await factory.PeersAsync();
        Exception? failure = null;
        try
        {
            var from = await AcceptanceSupport.ChangeLogHeadAsync(factory) + 1_000_000;
            var opened = await RunSkipAsync("open", "--type", MediaPlaneReconciler.Type, "--from", Text(from), "--reason", "listed", "--by", "operator");
            opened.ExitCode.Should().Be(0, opened.Log);
            var skipId = long.Parse(OpenedSkip().Match(opened.Log).Groups[1].Value, CultureInfo.InvariantCulture);
            factory.OnRestore(async () => await CloseIfOpenAsync(skipId));

            await Waits.UntilAsync(async () => await EveryMemberReadListsAsync(skipId, true), "every member's skips read lists the open skip");
            var listed = await RunSkipAsync("list");
            listed.ExitCode.Should().Be(0, listed.Log);
            listed.Log.Should().Contain($"Skip {skipId}: type {MediaPlaneReconciler.Type}, from seq {from}, opened by operator at ")
                .And.Contain(": listed");

            var closed = await RunSkipAsync("close", "--id", Text(skipId), "--by", "operator");
            closed.ExitCode.Should().Be(0, closed.Log);
            await Waits.UntilAsync(async () => await EveryMemberReadListsAsync(skipId, false), "every member's skips read drops the closed skip");
            var after = await RunSkipAsync("list");
            after.ExitCode.Should().Be(0, after.Log);
            after.Log.Should().NotContain($"Skip {skipId}:");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    [Fact]
    public async Task a_safe_mode_peer_shows_in_the_status_page_and_in_the_recovery_status()
    {
        await PrepareAsync("status-safe");
        await factory.PeersAsync();
        FencedReplica? safe = null;
        Exception? failure = null;
        try
        {
            safe = await StartSafeModePeerAsync("st-safe-recovery");
            var safeId = safe.ReplicaId;
            var shown = await PageWhenAsync(page => ReportOf(page, safeId) is not null, "the safe-mode peer's report reaches A");
            var listed = ReplicasOf(shown)[safeId];
            listed.GetProperty("safeMode").GetBoolean().Should().BeTrue();
            listed.GetProperty("safeModeReason").GetString().Should().NotBeNullOrWhiteSpace("the page says why it is in safe mode");
            BoxOf(shown, "cluster").GetProperty("fact").GetString().Should().StartWith("Replicas in safe mode");

            RecoveryStatusResponse? recovery = null;
            await UntilReportingAsync(
                async note =>
                {
                    recovery = await onA.GetFromJsonAsync<RecoveryStatusResponse>("/api/admin/recovery/status");
                    var peer = recovery!.Replicas.FirstOrDefault(replica => replica.ReplicaId == safeId);
                    note(peer is null ? "the peer is absent from the recovery read" : "the peer's safe mode was still null");
                    return peer?.SafeMode is not null;
                },
                "the recovery status reads the safe-mode peer's report");
            recovery!.SafeMode.Should().BeFalse("A itself is not in safe mode");
            recovery.Replicas.Should().ContainSingle(replica => replica.ReplicaId == safeId).Which.SafeMode.Should().BeTrue();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await StopAllAsync(failure, safe);
        }
    }

    private const string ClusterStatusRoute = "/api/admin/cluster/status";

    private TimeSpan LeaseTtl => factory.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.LeaseTtl;

    private TimeSpan MissingReplicaWindow =>
        factory.Services.GetRequiredService<IOptions<CoordinationOptions>>().Value.MissingReplicaWindow;

    private async Task<Guid> PrepareAsync(string name)
    {
        await factory.ResetDatabaseAsync();
        return await AcceptanceSupport.AdministratorAsync(factory, name);
    }

    private async Task<FencedReplica> StartSafeModePeerAsync(string name)
    {
        var id = $"{name}-{Guid.NewGuid():N}";
        var threshold = factory.Services.GetRequiredService<IOptions<BootstrapOptions>>().Value.AutoEngageThreshold;
        await AcceptanceSupport.ScalarAsync<object>(factory,
            """INSERT INTO bootstrap.replica_boot_state ("ReplicaId", "ConsecutiveFailures") VALUES (@id, @n)""", ("id", id), ("n", threshold));
        var replica = await factory.StartReplicaAsync(name, replicaId: id);
        replica.Services.GetRequiredService<ISafeModeState>().IsActive.Should().BeTrue("the replica booted past its failure threshold");
        return replica;
    }

    private async Task StopAllAsync(Exception? failure, params FencedReplica?[] replicas)
    {
        try
        {
            foreach (var replica in replicas)
            {
                if (replica is not null)
                {
                    ClusterAcceptanceFactory.FaultsOf(replica.Services).ClearAll();
                    await factory.StopReplicaAsync(replica);
                    if (await AcceptanceSupport.MemberStateAsync(factory, replica.ReplicaId) == "fenced")
                    {
                        await AcceptanceSupport.ScalarAsync<object>(
                            factory, "DELETE FROM reeve_cluster.member WHERE replica_id = @id", ("id", replica.ReplicaId));
                    }
                }
            }
        }
        catch (Exception stopFailure) when (failure is not null)
        {
            throw new AggregateException("A replica did not stop after the history failed.", failure, stopFailure);
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private async Task RetireAsync(Guid instanceId, Exception? failure)
    {
        try
        {
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var row = await db.PluginInstances.SingleAsync(item => item.Id == instanceId);
                row.SetEnabled(false, DateTimeOffset.UtcNow);
                await db.SaveChangesAsync();
            }

            await factory.PublishPluginInstanceAsync(instanceId);
            await Waits.UntilAsync(
                () => factory.Hosts.All(host =>
                    host.GetRequiredService<IPluginFaultSnapshot>().Faulted().All(fault => fault.InstanceId != instanceId)),
                "every host clears the retired instance's fault");
        }
        catch (Exception retireFailure) when (failure is not null)
        {
            throw new AggregateException("The plugin instance was not retired after the history failed.", failure, retireFailure);
        }
    }

    private Task<JsonElement> PageWhenAsync(Func<JsonElement, bool> accepted, string because, TimeSpan? bound = null) =>
        PageOnAsync(onA, page => Task.FromResult(accepted(page)), because, bound);

    private Task<JsonElement> PageWhenAsync(Func<JsonElement, Task<bool>> accepted, string because, TimeSpan? bound = null) =>
        PageOnAsync(onA, accepted, because, bound);

    private static async Task<JsonElement> PageOnAsync(
        HttpClient client, Func<JsonElement, Task<bool>> accepted, string because, TimeSpan? bound = null)
    {
        var limit = bound ?? Waits.Deferred;
        using var deadline = new CancellationTokenSource(limit);
        var last = "none seen";
        while (true)
        {
            var page = await ReadPageAsync(client);
            if (DegradedBoxes(page) is { Length: > 0 } degraded)
            {
                last = degraded;
            }
            else if (await accepted(page))
            {
                return page;
            }

            try
            {
                await Task.Delay(PagePoll, deadline.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Not within {limit.TotalSeconds:0} s: {because}. Last degraded box: {last}.");
            }
        }
    }

    private static async Task<JsonElement> ReadPageAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/system/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string DegradedBoxes(JsonElement page) =>
        string.Join("; ", new[] { "cluster", "plugins" }.Where(id => !HasDetail(page, id))
            .Select(id => $"{id} \"{BoxOf(page, id).GetProperty("fact").GetString()}\""));

    private static bool HasDetail(JsonElement page, string box) =>
        BoxOf(page, box).TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object;

    private static JsonElement BoxOf(JsonElement page, string id) =>
        page.GetProperty("boxes").EnumerateArray().Single(box => box.GetProperty("id").GetString() == id);

    private static Dictionary<string, JsonElement> ReplicasOf(JsonElement page) =>
        BoxOf(page, "cluster").GetProperty("detail").GetProperty("replicas").EnumerateArray()
            .ToDictionary(replica => replica.GetProperty("replicaId").GetString()!, StringComparer.Ordinal);

    private static HashSet<string> FaultsOf(JsonElement page, Guid instance) =>
        BoxOf(page, "plugins").GetProperty("detail").GetProperty("faults").EnumerateArray()
            .Where(fault => fault.GetProperty("instanceId").GetGuid() == instance)
            .Select(fault => fault.GetProperty("replicaId").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

    private static string[] IncompleteOf(JsonElement page) =>
        [.. page.GetProperty("incomplete").EnumerateArray().Select(id => id.GetString()!)];

    private static DateTimeOffset? ReportedAt(JsonElement replica) =>
        replica.GetProperty("reportedAtUtc") is { ValueKind: JsonValueKind.String } at ? at.GetDateTimeOffset() : null;

    private static DateTimeOffset? ReportOf(JsonElement page, string replicaId) =>
        ReplicasOf(page).TryGetValue(replicaId, out var replica) ? ReportedAt(replica) : null;

    private async Task<bool> LeaseEndedAsync(string replicaId, TimeSpan after) =>
        await AcceptanceSupport.ScalarAsync<bool?>(factory,
            "SELECT lease_expires_at + @after <= clock_timestamp() FROM reeve_cluster.member WHERE replica_id = @id",
            ("id", replicaId), ("after", after)) ?? false;

    private async Task<bool> NoValidLeaseAsync(string replicaId) =>
        await AcceptanceSupport.ScalarAsync<bool?>(factory,
            "SELECT NOT EXISTS (SELECT 1 FROM reeve_cluster.member WHERE replica_id = @id AND lease_expires_at > clock_timestamp())",
            ("id", replicaId)) == true;

    private async Task<bool> ReportedAfterLeaseAsync(string replicaId, DateTimeOffset reportedAt) =>
        await AcceptanceSupport.ScalarAsync<bool?>(factory,
            "SELECT @at > lease_expires_at FROM reeve_cluster.member WHERE replica_id = @id",
            ("id", replicaId), ("at", reportedAt.ToUniversalTime())) == true;

    private async Task<bool> OlderOnDatabaseThanAsync(DateTimeOffset at, TimeSpan age) =>
        await AcceptanceSupport.ScalarAsync<bool?>(factory,
            "SELECT clock_timestamp() - @at > @age", ("at", at.ToUniversalTime()), ("age", age)) == true;

    private static async Task<HostBuildSplit?> SplitOn(IServiceProvider host) =>
        await host.GetRequiredService<IHostBuildConsensus>().FindSplitAsync(CancellationToken.None);

    private static async Task<Dictionary<string, string>> ClusterMembersAsync(HttpClient client)
    {
        using var response = await client.GetAsync(ClusterStatusRoute);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("members").EnumerateArray().ToDictionary(
            member => member.GetProperty("replicaId").GetString()!, member => member.GetProperty("state").GetString()!, StringComparer.Ordinal);
    }

    private async Task<bool> EveryMemberReadListsAsync(long skipId, bool listed)
    {
        var read = await factory.Services.GetRequiredService<IClusterStatus>().ReadAsync(CancellationToken.None);
        var reads = read.Members.Where(member => ReplicaRunning.IsRunning(member))
            .SelectMany(member => member.Sections.Where(section => section.Name == "skips"))
            .Where(section => section.Values.ValueKind == JsonValueKind.Object
                && section.Values.TryGetProperty("open", out var open) && open.ValueKind == JsonValueKind.Array)
            .ToList();
        return reads.Count > 0 && reads.All(section => section.Values.GetProperty("open").EnumerateArray()
            .Any(skip => skip.GetProperty("id").GetInt64() == skipId) == listed);
    }

    private async Task CloseIfOpenAsync(long skipId)
    {
        var open = await AcceptanceSupport.ScalarAsync<bool?>(factory,
            "SELECT closed_at IS NULL FROM reeve_cluster.change_skip WHERE id = @id", ("id", skipId));
        if (open == true)
        {
            (await RunSkipAsync("close", "--id", Text(skipId), "--by", "operator")).ExitCode.Should().Be(0);
        }
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Interval(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    private static Guid ProcessOf(FencedReplica replica) => replica.Services.GetRequiredService<ReplicaProcessIdentity>().Local.ProcessId;

    private static async Task<IReadOnlyList<RollCensusMember>?> CensusOrNullAsync(IPluginRollCensus census, Action<string> note)
    {
        try
        {
            return await census.ReadAsync();
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            note($"{exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    private static async Task UntilReportingAsync(Func<Action<string>, Task<bool>> condition, string because)
    {
        var last = "none seen";
        try
        {
            await Waits.UntilAsync(() => condition(reason => last = reason), because);
        }
        catch (TimeoutException timeout)
        {
            throw new TimeoutException($"{timeout.Message} Last degraded state: {last}", timeout);
        }
    }

    private async Task<string> SeedRollReleaseAsync(string pluginTypeId, string version)
    {
        var repositoryId = Guid.NewGuid();
        var digest = new string('a', 64);
        var manifest = JsonSerializer.Serialize(new
        {
            pluginTypeId,
            version,
            displayName = "Roll Plugin",
            dllAssetName = "RollPlugin.dll",
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256 = digest,
        });
        var now = DateTimeOffset.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, $"acc-roll-{repositoryId:N}", "Roll Plugin", null, true, PluginRepositoryProvider.GitHub,
            defaultUserId, now));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, version, now, manifest,
            $"https://example.invalid/releases/{version}/RollPlugin.dll", digest, isYanked: false, now));
        await db.SaveChangesAsync();
        return repositoryId.ToString();
    }

    private static Task RollUntilAsync(IStage<WorkloadUpdateStageContext> stage, WorkloadUpdateStageContext context, Func<bool> reached, string because) =>
        Waits.UntilAsync(
            async () =>
            {
                await stage.UpAsync(context, CancellationToken.None);
                return reached();
            },
            because);

    private sealed class RecordingActivator : IPluginInstallActivator
    {
        private int turns;

        public int Turns => Volatile.Read(ref turns);

        public void Install(IServiceCollection services) => services.AddSingleton<IPluginInstallActivator>(this);

        public Task<ActivationOutcome> EnsureLocalAndActivateAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref turns);
            return Task.FromResult(ActivationOutcome.NotRun(installEvent.Version, DidNotRunReason.Busy, "recorded by the acceptance history"));
        }

        public Task<ActivationOutcome> EnsureLocalAndActivateAsync(
            PluginInstallEvent installEvent, RegistryCommit commit, CancellationToken cancellationToken) =>
            EnsureLocalAndActivateAsync(installEvent, cancellationToken);
    }

    private async Task<(int ExitCode, string Log)> RunSkipAsync(string verb, params string[] arguments)
    {
        var environment = ChildHostEnvironment.Serving(factory, "acc-skip-cli", "00:00:45", 60, out _);
        using var command = ChildHost.Start(environment, ["--cluster-skip", verb, .. arguments]);
        var exitCode = await command.WaitForExitAsync(AcceptanceSupport.ProcessTimeout);
        return (exitCode, command.Log);
    }

    [GeneratedRegex(@"Opened (\d+)")]
    private static partial Regex OpenedSkip();
}

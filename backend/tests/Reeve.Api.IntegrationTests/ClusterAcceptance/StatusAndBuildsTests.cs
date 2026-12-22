using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.Bootstrap;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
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
        onA.Dispose();
    }

    [Fact]
    public async Task with_Redis_cut_the_status_page_still_lists_the_replica_and_its_plugin_faults()
    {
        await PrepareAsync("status-redis");
        await factory.PeersAsync();
        Guid? instance = null;
        Exception? failure = null;
        try
        {
            var absent = await factory.CreatePluginInstanceAsync($"acc-absent-{Guid.NewGuid():N}", "Absent plugin");
            instance = absent;
            await factory.PublishPluginInstanceAsync(absent);
            var self = FenceSteps.ReplicaIdOf(factory.Services);
            await PageWhenAsync(page => FaultsOf(page, absent).Contains(self), "A reports the instance's fault");

            await factory.CutRedisAsync();
            var shown = await PageWhenAsync(_ => true, "A answers without Redis");

            ReplicasOf(shown)[self].GetProperty("answered").GetBoolean().Should().BeTrue();
            FaultsOf(shown, absent).Should().Contain(self);
            IncompleteOf(shown).Should().NotContain(self);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
            if (instance is { } retired)
            {
                await RetireAsync(retired, failure);
            }
        }
    }

    [Fact]
    public async Task a_fenced_replica_shows_the_status_page_returns_its_logs_and_restarts_when_asked()
    {
        await PrepareAsync("status-fenced");
        await factory.PeersAsync();
        FencedReplica? fenced = null;
        Exception? failure = null;
        try
        {
            var stops = new StopRecorder();
            fenced = await factory.StartReplicaAsync("st-fenced", stops.Install, LongRejoinBackoff);
            await factory.StallFenceAsync(fenced.Services);
            await ReplicaPhases.WaitForPhaseAsync(fenced.Services, ReplicaPhase.Fenced, RowsBound);

            var page = await ReadPageAsync(fenced.Client);
            ReplicasOf(page)[fenced.ReplicaId].GetProperty("answered").GetBoolean().Should().BeTrue();

            var logs = await fenced.Client.GetFromJsonAsync<SystemReplicaLogsResponse>($"/api/system/replicas/{fenced.ReplicaId}/logs");
            logs!.ReplicaId.Should().Be(fenced.ReplicaId);
            logs.Lines.Should().NotBeEmpty();

            using var restart = await fenced.Client.PostAsJsonAsync(
                $"/api/system/replicas/{fenced.ReplicaId}/restart", new SystemReplicaRestartRequest(true));
            restart.StatusCode.Should().Be(HttpStatusCode.Accepted, await restart.Content.ReadAsStringAsync());
            stops.Requests.Should().Be(1, "the request reached the fenced replica");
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

    private const string ClusterStatusRoute = "/api/admin/cluster/status";

    private async Task<Guid> PrepareAsync(string name)
    {
        await factory.ResetDatabaseAsync();
        return await AcceptanceSupport.AdministratorAsync(factory, name);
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

    private async Task<JsonElement> PageWhenAsync(Func<JsonElement, bool> accepted, string because)
    {
        using var deadline = new CancellationTokenSource(Waits.Deferred);
        var last = "none seen";
        while (true)
        {
            var page = await ReadPageAsync(onA);
            if (DegradedBoxes(page) is { Length: > 0 } degraded)
            {
                last = degraded;
            }
            else if (accepted(page))
            {
                return page;
            }

            try
            {
                await Task.Delay(PagePoll, deadline.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Not within {Waits.Deferred.TotalSeconds:0} s: {because}. Last degraded box: {last}.");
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

    private sealed class StopRecorder : IReplicaRequestHandler<StopReplica, StopAccepted>
    {
        private int requests;

        public int Requests => Volatile.Read(ref requests);

        public void Install(IServiceCollection services) => services.AddSingleton<IReplicaRequestHandler<StopReplica, StopAccepted>>(this);

        public Task<StopAccepted> HandleAsync(StopReplica request, CancellationToken ct)
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new StopAccepted());
        }
    }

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

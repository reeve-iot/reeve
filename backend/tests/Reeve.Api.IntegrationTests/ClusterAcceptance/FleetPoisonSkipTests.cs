using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Api.IntegrationTests.Bootstrap;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Requests;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed partial class FleetPoisonSkipTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string Poisoned = MediaPlaneReconciler.Type;
    private static readonly TimeSpan Rejoin = TimeSpan.FromSeconds(90);
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        factory.Clock.Reset();
        host.Dispose();
    }

    [Fact]
    public async Task A_type_every_replica_fails_on_fences_the_fleet_until_the_skip_command_opens_a_skip_and_its_close_repays_the_debt()
    {
        await factory.ResetDatabaseAsync();
        var (b, c) = await factory.PeersAsync();
        await AcceptanceSupport.AdministratorAsync(factory, "skip");
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var device = await factory.CreateLogicalDeviceAsync("Light", "kitchen", null, plugin, "ext-1");
        await factory.AwaitAppliedAsync();
        factory.AssertStillServing();
        Switches(b.Services).Should().Be(new StoredMediaPlaneSwitches(true, true, true), "no row reads all on");
        var head = await AcceptanceSupport.ChangeLogHeadAsync(factory);
        Exception? failure = null;
        try
        {
            factory.ArmEverywhere(Poisoned);
            using (var poison = await host.PutAsJsonAsync(
                "api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(false, true, false)))
            {
                poison.StatusCode.Should().Be(HttpStatusCode.Accepted);
                (await AcceptanceSupport.ErrorCodeAsync(poison)).Should().Be("write_unconfirmed");
            }

            foreach (var replica in factory.Hosts)
            {
                await ReplicaPhases.WaitUntilNotAsync(replica, ReplicaPhase.Serving, Rejoin);
            }

            var entry = await AcceptanceSupport.FirstEntryAfterAsync(factory, Poisoned, head);
            var opened = await RunSkipAsync("open", "--type", Poisoned, "--from", Text(entry), "--reason", "acceptance", "--by", "operator");
            opened.ExitCode.Should().Be(0, opened.Log);
            var skip = OpenedSkip().Match(opened.Log);
            skip.Success.Should().BeTrue(opened.Log);
            var skipId = skip.Groups[1].Value;
            factory.OnRestore(async () => (await RunSkipAsync("close", "--id", skipId, "--by", "operator")).ExitCode.Should().Be(0));

            await factory.AssertAllServingAsync(Rejoin);
            foreach (var replica in new[] { b.Services, c.Services })
            {
                Switches(replica).Should().Be(new StoredMediaPlaneSwitches(true, true, true), "the skipped entry is a debt the replica did not apply");
            }

            var (rename, renameTime) = await AcceptanceSupport.TimedAsync(() => host.PutAsJsonAsync(
                $"api/logical-devices/{device}/name", new RenameLogicalDeviceRequest("galley")));
            using (rename)
            {
                await AcceptanceSupport.AssertAcknowledgedAsync(factory, rename, renameTime, underSkip: true);
                AcceptanceSupport.SkippedTypes(rename).Should().Contain(Poisoned, "the acknowledgement says it may not have applied the skipped type");
            }

            foreach (var replica in new[] { b.Services, c.Services })
            {
                PinnedRead.Read<DeviceState, string?>(replica, DeviceReconciler.Type, state => state.NameOf(device))
                    .Should().Be("galley", "a type that is not skipped is applied and acknowledged as before");
            }

            factory.DisarmAll();
            var closed = await RunSkipAsync("close", "--id", skipId, "--by", "operator");
            closed.ExitCode.Should().Be(0, closed.Log);
            var repair = ClosedRepairSeq().Match(closed.Log);
            repair.Success.Should().BeTrue(closed.Log);
            foreach (var replica in new[] { b.Services, c.Services, factory.Services })
            {
                await Waits.UntilAsync(
                    () => Switches(replica) == new StoredMediaPlaneSwitches(false, true, false, false), "the replica applies the repair entry");
            }

            var (again, againTime) = await AcceptanceSupport.TimedAsync(() => host.PutAsJsonAsync(
                "api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(true, false, true)));
            using (again)
            {
                await AcceptanceSupport.AssertAcknowledgedAsync(factory, again, againTime);
            }

            foreach (var replica in new[] { b.Services, c.Services })
            {
                Switches(replica).Should().Be(new StoredMediaPlaneSwitches(true, false, true, false), "the type is applied and acknowledged again");
            }

            var refused = await RunSkipAsync("open", "--type", Poisoned, "--from", "1", "--reason", "acceptance", "--by", "operator");
            refused.ExitCode.Should().Be(2, refused.Log);
            var acked = RefusedAckedSeq().Match(refused.Log);
            acked.Success.Should().BeTrue(refused.Log);
            long.Parse(acked.Groups[1].Value, CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(
                long.Parse(repair.Groups[1].Value, CultureInfo.InvariantCulture), "the acknowledged writes after the repair raised it");
            factory.AssertStillServing();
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

    private static StoredMediaPlaneSwitches Switches(IServiceProvider replica) =>
        PinnedRead.Read<StoredMediaPlaneSwitches, StoredMediaPlaneSwitches>(replica, Poisoned, state => state);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private async Task<(int ExitCode, string Log)> RunSkipAsync(string verb, params string[] arguments)
    {
        var environment = ChildHostEnvironment.Serving(factory, "acc-skip-cli", "00:00:30", 60, out _);
        using var command = ChildHost.Start(environment, ["--cluster-skip", verb, .. arguments]);
        var exitCode = await command.WaitForExitAsync(AcceptanceSupport.ProcessTimeout);
        return (exitCode, command.Log);
    }

    [GeneratedRegex(@"Refused\(AckedSeq (\d+)\)")]
    private static partial Regex RefusedAckedSeq();

    [GeneratedRegex(@"Opened (\d+)")]
    private static partial Regex OpenedSkip();

    [GeneratedRegex(@"Closed \d+, repair seq (\d+)")]
    private static partial Regex ClosedRepairSeq();
}

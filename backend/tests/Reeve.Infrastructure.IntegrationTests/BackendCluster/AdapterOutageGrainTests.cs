using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Core.Internal;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workloads.Gateway.Outage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class AdapterOutageGrainTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task Every_activation_forgets_the_old_streaks_before_its_first_pass()
    {
        var pass = new RecordingPass();
        await using var cluster = await BackendTestCluster.StartAsync(
            1,
            new SiloSetup(
                (services, _) =>
                {
                    services.AddSingleton<ISessionOutagePass>(pass);
                    services.AddBackendSiloService<ISessionOutagePass>();
                },
                [typeof(AdapterOutageGrain).Assembly]));
        var grain = cluster.Silos[0].Grains.GetGrain<IAdapterOutageGrain>(0);

        await grain.EnsureRunning();
        var first = await pass.NextAsync(2);
        await grain.Cast<IGrainManagementExtension>().DeactivateOnIdle();
        await grain.EnsureRunning();
        var second = await pass.NextAsync(2);

        first.Should().Equal(RecordingPass.ResetStep, RecordingPass.RunStep);
        second.Should().Equal(RecordingPass.ResetStep, RecordingPass.RunStep);
    }

    private sealed class RecordingPass : ISessionOutagePass
    {
        public const string ResetStep = "reset";
        public const string RunStep = "run";

        private readonly Channel<string> steps = Channel.CreateUnbounded<string>();

        public void Reset() => steps.Writer.TryWrite(ResetStep);

        public Task RunAsync(CancellationToken cancellationToken)
        {
            steps.Writer.TryWrite(RunStep);
            return Task.CompletedTask;
        }

        public async Task<IReadOnlyList<string>> NextAsync(int count)
        {
            using var budget = new CancellationTokenSource(Generous);
            var taken = new List<string>();
            while (taken.Count < count)
            {
                taken.Add(await steps.Reader.ReadAsync(budget.Token));
            }

            return taken;
        }
    }
}

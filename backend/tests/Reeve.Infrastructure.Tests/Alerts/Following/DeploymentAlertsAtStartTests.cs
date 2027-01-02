using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Configuration.Live;
using Xunit;

namespace Reeve.Infrastructure.Tests.Alerts.Following;

public sealed class DeploymentAlertsAtStartTests
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task The_start_asks_for_both_deployment_alerts_and_asks_again_after_a_failure()
    {
        var time = new ObservedTime();
        var events = new FailingOnce();
        await using var services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()))
            .BuildServiceProvider();
        using var start = new DeploymentAlertsAtStart(services.GetRequiredService<IServiceScopeFactory>(), events, time,
            NullLogger<DeploymentAlertsAtStart>.Instance);

        await start.StartAsync(CancellationToken.None);
        await time.TimerStartedAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(5));
        using var limit = new CancellationTokenSource(Hang);

        (await events.Raised.ReadAsync(limit.Token)).Should().BeOfType<HomeLocationChanged>();
        (await events.Raised.ReadAsync(limit.Token)).Should().BeOfType<PluginTypeChanged>()
            .Which.TypeId.Should().Be(WorkflowScriptingSwitch.ScriptPluginTypeId);
        await start.ExecuteTask!.WaitAsync(Hang);
    }

    private sealed class FailingOnce : IBusinessEvents
    {
        private readonly Channel<object> raised = Channel.CreateUnbounded<object>();
        private bool failed;

        public ChannelReader<object> Raised => raised.Reader;

        public void Raise<TEvent>(ReeveDbContext db, TEvent happened)
            where TEvent : class
        {
            if (!failed)
            {
                failed = true;
                throw new InvalidOperationException("no database yet");
            }

            raised.Writer.TryWrite(happened);
        }
    }
}

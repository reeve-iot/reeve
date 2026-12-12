using AwesomeAssertions;
using Reeve.Infrastructure.Tests.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed partial class ExternalPoolSessionsTests
{
    private static readonly AsyncLocal<string?> RequestScope = new();

    [Fact]
    public async Task A_session_of_a_pool_that_connects_does_not_run_in_the_execution_context_of_the_request_that_dialled()
    {
        var slots = new FakeSlots(new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slots.ReleaseScript = _ =>
        {
            seen.TrySetResult(RequestScope.Value);
            return Task.FromResult(true);
        };
        await using var rig = new Rig(slots: slots);
        RequestScope.Value = "the dialling request";
        Dial dial;
        try
        {
            dial = await rig.ConnectAsync("garage");
        }
        finally
        {
            RequestScope.Value = null;
        }

        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        rig.Time.Advance(rig.Sessions.Grace);

        (await seen.Task.WaitAsync(HangGuard)).Should().BeNull("the session outlives the request and must not inherit its cluster scope");
    }
}

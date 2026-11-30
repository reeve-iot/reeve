using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterHost.Generations;

[Collection("IntegrationTests")]
public sealed class GenerationReaderTests(ReeveApiFactory factory)
{
    private static readonly TimeSpan Wait = GenerationProbe.Wait;

    [Fact]
    public async Task A_request_reads_its_pinned_state_after_a_later_write_is_acknowledged()
    {
        await factory.ResetDatabaseAsync();
        var gate = new GenerationProbeGate();
        await using var replica = await FencedReplica.StartServingAsync(factory, GenerationProbe.Registrations(gate));
        var key = Guid.NewGuid().ToString("N");

        var pinned = replica.Client.GetAsync("/test-cluster/generation/r1");
        await gate.Entered("r1").WaitAsync(Wait);
        await GenerationProbe.AppendAndAcknowledgeAsync(factory.Services, key);
        await GenerationProbe.WaitUntilCurrentHoldsAsync(replica.Services, key);
        gate.Release("r1");

        using var response = await pinned.WaitAsync(Wait);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("served").GetBoolean().Should().BeTrue("a serving replica answers a state to both reads");
        body.GetProperty("sameObject").GetBoolean().Should().BeTrue();
        Keys(body, "firstKeys").Should().NotContain(key);
        Keys(body, "secondKeys").Should().NotContain(key);

        gate.Release("r2");
        using var later = await replica.Client.GetAsync("/test-cluster/generation/r2");
        Keys(JsonDocument.Parse(await later.Content.ReadAsStringAsync()).RootElement, "firstKeys").Should().Contain(key);
    }

    [Fact]
    public async Task An_action_reads_the_generation_it_pinned_after_a_later_write_is_acknowledged()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory, GenerationProbe.Registrations(new GenerationProbeGate()));
        var runner = replica.Services.GetRequiredService<IConfigActionRunner>();
        var view = replica.Services.GetRequiredService<IConfigView<GenerationProbeState>>();
        var key = Guid.NewGuid().ToString("N");
        GenerationProbeState? first = null;
        GenerationProbeState? second = null;

        var ran = await runner.TryRunAsync(async ct =>
        {
            first = view.TryGet();
            await GenerationProbe.AppendAndAcknowledgeAsync(factory.Services, key);
            await GenerationProbe.WaitUntilCurrentHoldsAsync(replica.Services, key);
            second = view.TryGet();
        }, CancellationToken.None);

        ran.Should().BeTrue();
        first.Should().NotBeNull();
        ReferenceEquals(first, second).Should().BeTrue("both reads answer the generation the action pinned");
        second!.Keys.Should().NotContain(key);

        var next = await ReadInNewActionAsync(replica.Services);
        next.Should().NotBeNull();
        next!.Keys.Should().Contain(key);
    }

    [Fact]
    public async Task On_a_fenced_replica_an_action_gets_no_generation_and_does_not_run()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory, GenerationProbe.Registrations(new GenerationProbeGate()));
        await replica.FenceAsync();
        var runner = replica.Services.GetRequiredService<IConfigActionRunner>();
        var view = replica.Services.GetRequiredService<IConfigView<GenerationProbeState>>();
        var accessor = replica.Services.GetRequiredService<IClusterScopeAccessor>();
        var ran = false;

        var result = await runner.TryRunAsync(_ =>
        {
            ran = true;
            return Task.CompletedTask;
        }, CancellationToken.None);

        result.Should().BeFalse();
        ran.Should().BeFalse();
        using (accessor.BeginUnitOfWork())
        {
            view.TryGet().Should().BeNull();
        }
    }

    [Fact]
    public async Task An_action_begun_after_an_acknowledged_write_on_another_replica_reads_it()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory, GenerationProbe.Registrations(new GenerationProbeGate()));
        var key = Guid.NewGuid().ToString("N");

        await GenerationProbe.AppendAndAcknowledgeAsync(factory.Services, key);

        var state = await ReadInNewActionAsync(replica.Services);
        state.Should().NotBeNull();
        state!.Keys.Should().Contain(key);
    }

    private static async Task<GenerationProbeState?> ReadInNewActionAsync(IServiceProvider replica)
    {
        var runner = replica.GetRequiredService<IConfigActionRunner>();
        var view = replica.GetRequiredService<IConfigView<GenerationProbeState>>();
        GenerationProbeState? state = null;
        var ran = await runner.TryRunAsync(_ =>
        {
            state = view.TryGet();
            return Task.CompletedTask;
        }, CancellationToken.None);
        ran.Should().BeTrue();
        return state;
    }

    private static string[] Keys(JsonElement body, string property) =>
        body.GetProperty(property).EnumerateArray().Select(element => element.GetString()!).ToArray();
}

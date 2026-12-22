using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;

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
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        body.GetProperty("served").GetBoolean().Should().BeTrue("a serving replica answers a state to both reads");
        body.GetProperty("sameObject").GetBoolean().Should().BeTrue();
        Keys(body, "firstKeys").Should().NotContain(key);
        Keys(body, "secondKeys").Should().NotContain(key);

        gate.Release("r2");
        using var later = await replica.Client.GetAsync("/test-cluster/generation/r2");
        Keys(JsonElement.Parse(await later.Content.ReadAsStringAsync()), "firstKeys").Should().Contain(key);
    }

    [Fact]
    public async Task A_fenced_replica_answers_no_state()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory, GenerationProbe.Registrations(new GenerationProbeGate()));
        var view = replica.Services.GetRequiredService<IConfigView<GenerationProbeState>>();
        view.TryGet().Should().NotBeNull();

        await replica.FenceAsync();

        view.TryGet().Should().BeNull();
    }

    [Fact]
    public async Task A_read_after_an_acknowledged_write_on_another_replica_sees_it()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory, GenerationProbe.Registrations(new GenerationProbeGate()));
        var key = Guid.NewGuid().ToString("N");

        await GenerationProbe.AppendAndAcknowledgeAsync(factory.Services, key);

        replica.Services.GetRequiredService<IConfigView<GenerationProbeState>>().Current.Keys.Should().Contain(key);
    }

    private static string[] Keys(JsonElement body, string property) =>
        body.GetProperty(property).EnumerateArray().Select(element => element.GetString()!).ToArray();
}

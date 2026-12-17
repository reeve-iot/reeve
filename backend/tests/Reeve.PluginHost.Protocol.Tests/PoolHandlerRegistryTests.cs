using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolHandlerRegistryTests
{
    private static readonly PoolRequestHandler Handler = (_, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(1));

    [Fact]
    public void A_registered_handler_is_found_by_its_target_and_an_unregistered_target_is_not()
    {
        var registry = new PoolHandlerRegistry();
        registry.Handle("a.target", Handler);

        registry.TryFind("a.target", out var found).Should().BeTrue();
        found.Should().BeSameAs(Handler);
        registry.TryFind("other.target", out _).Should().BeFalse();
    }

    [Fact]
    public void A_second_handler_for_one_target_is_refused()
    {
        var registry = new PoolHandlerRegistry();
        registry.Handle("a.target", Handler);

        var again = () => registry.Handle("a.target", Handler);

        again.Should().Throw<ArgumentException>().WithMessage("*a.target*");
    }

    [Fact]
    public void Nothing_can_be_registered_once_the_registry_is_sealed_and_what_was_registered_stays()
    {
        var registry = new PoolHandlerRegistry();
        registry.Handle("a.target", Handler);
        registry.Seal();

        var late = () => registry.Handle("b.target", Handler);

        late.Should().Throw<InvalidOperationException>();
        registry.TryFind("a.target", out _).Should().BeTrue();
    }

    [Fact]
    public async Task The_typed_registration_reads_the_request_and_writes_the_response_with_the_given_type_infos()
    {
        var registry = new PoolHandlerRegistry();
        registry.Handle("a.target", PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolPingResponse, (request, _, _) => Task.FromResult(new PoolPingResponse(request.ProcessId + 1, request.Build)));
        registry.TryFind("a.target", out var handler);

        var answer = await handler!(new PoolRequestContext("a.target", new Dictionary<string, string>()), JsonSerializer.SerializeToElement(new PoolPingResponse(1, "b"), PoolProtocolJson.Default.PoolPingResponse), CancellationToken.None);

        answer.Deserialize(PoolProtocolJson.Default.PoolPingResponse).Should().Be(new PoolPingResponse(2, "b"));
    }

    [Fact]
    public async Task The_typed_registration_refuses_a_request_that_does_not_fit_its_type()
    {
        var registry = new PoolHandlerRegistry();
        registry.Handle("a.target", PoolProtocolJson.Default.PoolPingResponse, PoolProtocolJson.Default.PoolEmpty, (_, _, _) => Task.FromResult(new PoolEmpty()));
        registry.TryFind("a.target", out var handler);

        var call = () => handler!(new PoolRequestContext("a.target", new Dictionary<string, string>()), JsonSerializer.SerializeToElement("not an object"), CancellationToken.None);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
    }

    [Fact]
    public void The_ended_token_of_the_registry_is_the_one_it_was_given()
    {
        using var ended = new CancellationTokenSource();

        new PoolHandlerRegistry(ended.Token).Ended.Should().Be(ended.Token);
    }
}

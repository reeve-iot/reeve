using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RevealCallbackReceiverTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private sealed class FakeReveal(Func<string, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>> run) : IPooledBlockReveal
    {
        public List<string> Asked { get; } = [];

        public ValueTask<IReadOnlyDictionary<string, string>?> RevealAsync(string input, CancellationToken cancellationToken)
        {
            Asked.Add(input);
            return run(input, cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Coded(string code) : Exception("the library refused"), IWorkflowCodedException
    {
        public string Code => code;
    }

    private static FakeReveal Revealing(params (string Key, string Value)[] values) =>
        new((_, _) => ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(values.ToDictionary(pair => pair.Key, pair => pair.Value)));

    private static FakeReveal Throwing(Exception exception) => new((_, _) => throw exception);

    private static JsonElement Ask(string input = "Headers") =>
        PoolTypeForwardWire.WriteRevealRequest(new RevealCallbackRequest(input));

    private static async Task<RevealCallbackAnswer> AnswerAsync(IPooledBlockReveal reveal, bool fits = true, JsonElement? body = null, CancellationToken cancellationToken = default)
    {
        var text = await new RevealCallbackReceiver(reveal, _ => fits).ReceiveAsync(body ?? Ask(), cancellationToken).WaitAsync(Guard);
        return PoolTypeForwardWire.ReadRevealAnswer(text!);
    }

    [Fact]
    public async Task A_reveal_the_backend_can_make_is_answered_with_the_plaintext_map()
    {
        var reveal = Revealing(("Authorization", "plain-value"));

        var answer = await AnswerAsync(reveal);

        answer.Values.Should().BeEquivalentTo(new Dictionary<string, string> { ["Authorization"] = "plain-value" });
        (answer.Code, answer.Message).Should().Be((null, null));
        reveal.Asked.Should().Equal("Headers");
    }

    [Fact]
    public async Task An_input_the_backend_did_not_send_is_answered_with_no_values_and_no_fault()
    {
        var answer = await AnswerAsync(new FakeReveal((_, _) => ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(null)));

        (answer.Values, answer.Code).Should().Be((null, null));
    }

    [Fact]
    public async Task A_workflow_coded_refusal_is_answered_inside_the_ok_body_with_its_workflow_code_and_message()
    {
        var answer = await AnswerAsync(Throwing(new Coded("secret-unresolved")));

        (answer.Code, answer.Message, answer.Workflow).Should().Be(("secret-unresolved", "the library refused", true));
        answer.Values.Should().BeNull();
    }

    [Fact]
    public async Task A_pool_fault_of_the_reveal_is_answered_with_its_pool_code_and_is_not_marked_as_a_workflow_code()
    {
        var answer = await AnswerAsync(Throwing(new PoolCallException(HostFaultCodes.ArgumentInvalid, "The input holds no map.")));

        (answer.Code, answer.Message, answer.Workflow).Should().Be((HostFaultCodes.ArgumentInvalid, "The input holds no map.", false));
    }

    [Fact]
    public async Task Any_other_failure_is_answered_with_the_pool_code_the_host_would_have_given_it_and_never_thrown()
    {
        var answer = await AnswerAsync(Throwing(new InvalidOperationException("broken")));

        (answer.Code, answer.Workflow).Should().Be((HostFaultCodes.InvalidOperation, false));
        answer.Message.Should().Contain("broken");
    }

    [Fact]
    public async Task A_body_that_is_not_a_reveal_request_is_answered_as_a_malformed_request_and_asks_nothing()
    {
        var reveal = Revealing();

        var answer = await AnswerAsync(reveal, body: JsonSerializer.SerializeToElement(new { nope = 1 }));

        answer.Code.Should().Be(PoolCallCodes.MalformedRequest);
        reveal.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Plaintext_that_does_not_fit_the_relay_is_answered_as_a_fault_without_the_plaintext()
    {
        var answer = await new RevealCallbackReceiver(Revealing(("Authorization", "plain-value")), body => !(body ?? "").Contains("plain-value"))
            .ReceiveAsync(Ask(), CancellationToken.None).WaitAsync(Guard);

        var read = PoolTypeForwardWire.ReadRevealAnswer(answer!);
        read.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
        answer.Should().NotContain("plain-value");
        read.Values.Should().BeNull();
    }

    [Fact]
    public async Task A_cancellation_of_the_delivery_is_not_answered_so_the_session_ends_late()
    {
        using var cancellation = new CancellationTokenSource();
        var reveal = new FakeReveal(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return null;
        });

        var receive = new RevealCallbackReceiver(reveal, _ => true).ReceiveAsync(Ask(), cancellation.Token);
        await cancellation.CancelAsync();

        await receive.Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void An_answer_printed_names_no_value()
    {
        var answer = new RevealCallbackAnswer(new Dictionary<string, string> { ["Authorization"] = "plain-value" }, null, null, false);

        answer.ToString().Should().NotContain("plain-value");
    }
}

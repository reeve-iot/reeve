using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Types;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.PluginHost.Tests.Types.BlockRig;

namespace Reeve.PluginHost.Tests.Types;

public sealed class BlockTypeEndpointsTests
{
    private const string PluginTypeId = "pool-fixture";

    [Fact]
    public async Task A_coded_exception_keeps_its_code()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.throwing", ("Kind", "\"coded\""), ("Code", "\"my-own-code\"")));

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindCoded);
        failure.Data[BlockFaults.WorkflowCodeKey].Should().Be("my-own-code");
        failure.Data[BlockFaults.ExceptionTypeKey].Should().Be("PoolCodedException");
        failure.Message.Should().Contain("own code");
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    public async Task A_coded_exception_with_a_blank_code_is_kind_other(string code)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.throwing", ("Kind", "\"coded\""), ("Code", code)));

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindOther);
        failure.Data.Should().NotContainKey(BlockFaults.WorkflowCodeKey);
    }

    [Fact]
    public async Task A_coded_exception_whose_code_cannot_be_read_is_kind_other()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.throwing", ("Kind", "\"unreadable-code\"")));

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindOther);
        failure.Data[BlockFaults.ExceptionTypeKey].Should().Be("PoolUnreadableCodeException");
    }

    [Fact]
    public async Task An_http_failure_keeps_its_kind()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.throwing", ("Kind", "\"http\"")));

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindHttp);
        failure.Data[BlockFaults.ExceptionTypeKey].Should().Be("HttpRequestException");
        failure.Message.Should().Contain("request failed");
    }

    [Fact]
    public async Task A_task_cancelled_by_the_block_keeps_its_kind()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.throwing", ("Kind", "\"task-cancelled\"")));

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindTaskCancelled);
        failure.Data[BlockFaults.ExceptionTypeKey].Should().Be("TaskCanceledException");
    }

    [Theory]
    [InlineData("other", "InvalidOperationException")]
    [InlineData("suspend", "PoolSuspendRequestedException")]
    [InlineData("argument", "ArgumentException")]
    public async Task Any_other_exception_is_kind_other_with_its_type_name(string kind, string typeName)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.throwing", ("Kind", $"\"{kind}\"")));

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindOther);
        failure.Data[BlockFaults.ExceptionTypeKey].Should().Be(typeName);
    }

    [Fact]
    public async Task An_unknown_block_id_answers_block_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.nothing-like-it"));

        failure.Code.Should().Be(BlockFaults.Unknown);
        failure.Message.Should().Contain("pool-fixture.nothing-like-it");
    }

    [Fact]
    public async Task A_cancelled_execution_cancels_the_block_s_token()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();
        using var probe = new ProbeFile();
        using var cancel = new CancellationTokenSource();

        var running = rig.ExecuteBlockAsync(binding, Request("pool-fixture.parking", ("Probe", JsonOf(probe.Path))), cancel.Token);
        await probe.WaitForLineAsync("entered");
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await probe.WaitForLineAsync("cancelled");
    }

    [Fact]
    public async Task A_secret_input_is_revealed_by_a_host_call_naming_the_input_and_the_handle()
    {
        RevealAnswers reveals = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => reveals = started.AnswerReveals());
        var binding = await rig.OpenBlockScopeAsync();
        reveals.Values = new Dictionary<string, string> { ["Authorization"] = "plain-token" };
        var handle = Guid.NewGuid();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.reveal", ("Headers", """{"Authorization":"stored-form"}""")) with { RevealHandle = handle });

        outputs["Revealed"].GetProperty("Authorization").GetString().Should().Be("plain-token");
        var request = reveals.Requests.Should().ContainSingle().Which;
        request.Input.Should().Be("Headers");
        request.RevealHandle.Should().Be(handle);
        request.SubjectId.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task A_reveal_without_a_handle_returns_the_value_unchanged()
    {
        RevealAnswers reveals = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => reveals = started.AnswerReveals());
        var binding = await rig.OpenBlockScopeAsync();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.reveal", ("Headers", """{"Authorization":"as-it-came"}""")));

        outputs["Revealed"].GetProperty("Authorization").GetString().Should().Be("as-it-came");
        reveals.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_null_reveal_answer_returns_the_value_unchanged()
    {
        RevealAnswers reveals = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => reveals = started.AnswerReveals());
        var binding = await rig.OpenBlockScopeAsync();
        reveals.Values = null;

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.reveal", ("Headers", """{"Authorization":"as-it-came"}""")) with { RevealHandle = Guid.NewGuid() });

        outputs["Revealed"].GetProperty("Authorization").GetString().Should().Be("as-it-came");
        reveals.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refused_reveal_keeps_its_workflow_code()
    {
        RevealAnswers reveals = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => reveals = started.AnswerReveals());
        var binding = await rig.OpenBlockScopeAsync();
        reveals.Fault = new PoolCallException("reveal_refused", "The secret cannot be resolved.", new Dictionary<string, string> { [BlockFaults.WorkflowCodeKey] = "secret-unresolved" });

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.reveal", ("Headers", """{"Authorization":"stored"}""")) with { RevealHandle = Guid.NewGuid() });

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindCoded);
        failure.Data[BlockFaults.WorkflowCodeKey].Should().Be("secret-unresolved");
    }

    [Fact]
    public async Task A_refused_reveal_without_a_workflow_code_is_kind_other()
    {
        RevealAnswers reveals = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => reveals = started.AnswerReveals());
        var binding = await rig.OpenBlockScopeAsync();
        reveals.Fault = new PoolCallException("reveal_refused", "The handle is unknown.");

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.reveal", ("Headers", """{"Authorization":"stored"}""")) with { RevealHandle = Guid.NewGuid() });

        failure.Code.Should().Be(BlockFaults.Failed);
        failure.Data[BlockFaults.KindKey].Should().Be(BlockFaults.KindOther);
        failure.Data[BlockFaults.ExceptionTypeKey].Should().Be("HostCallFailedException");
    }

    [Fact]
    public async Task Two_reveals_of_one_execution_reach_the_backend_one_after_the_other()
    {
        RevealAnswers reveals = null!;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => reveals = started.AnswerReveals());
        var binding = await rig.OpenBlockScopeAsync();
        reveals.Values = new Dictionary<string, string> { ["Authorization"] = "plain" };
        var hold = reveals.Hold = new PoolRig.Hold();

        var running = rig.OutputsAsync(binding, Request("pool-fixture.reveal", ("Headers", """{"Authorization":"stored"}"""), ("Twice", "true")) with { RevealHandle = Guid.NewGuid() });
        await Guarded.For(hold.Entered, "the first reveal to reach the backend");
        reveals.Requests.Should().ContainSingle("the second reveal waits for the first");
        hold.Release();
        await Guarded.For(running, "the execution to end");

        reveals.Requests.Should().HaveCount(2);
        reveals.MostInFlight.Should().Be(1);
    }

    [Fact]
    public async Task The_context_refuses_services_expressions_and_sub_canvases_with_the_in_process_messages()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();
        var request = Request("pool-fixture.context") with { DeclaredOutputs = ["First", "Second"] };

        var report = Report(await rig.OutputsAsync(binding, request));

        report["NodeId"].Should().Be("node-1");
        report["ExecutionId"].Should().Be(request.ExecutionId.ToString("D"));
        report["UserId"].Should().Be(request.UserId.ToString("D"));
        report["DeclaredOutputs"].Should().Be("First,Second");
        report["Types"].Should().Be("0");
        report["Logger"].Should().Be("set");
        report["Service"].Should().Be("null");
        report["Expression"].Should().Be("InvalidOperationException: A plugin block evaluates no engine expression: it receives its inputs as values.");
        report["SubCanvas"].Should().Be("InvalidOperationException: A plugin block runs no sub-canvas: sub-canvases belong to the host's built-in control-flow blocks.");
        report["TrySubCanvas"].Should().Be(report["SubCanvas"]);
    }

    [Fact]
    public async Task The_block_s_host_services_are_the_scope_s()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        var grant = PoolRig.ScopeGrantOf("sha-1") with { GrantedPermissions = ["network", "devices.read"], Facades = [HostFacades.Cache] };
        await rig.CallAsync(
            ScopeTargets.Open,
            new OpenScopeRequest(binding, Guid.NewGuid(), grant),
            PoolPluginJson.Default.OpenScopeRequest,
            Reeve.PluginHost.Protocol.Messages.PoolProtocolJson.Default.PoolEmpty,
            null,
            CancellationToken.None);

        var report = Report(await rig.OutputsAsync(binding, Request("pool-fixture.context")));

        report["Granted"].Should().Be("devices.read,network");
        report["Cache"].Should().Be("set");
        report["HasCache"].Should().Be("True");
        report["Settings"].Should().Be("null");
    }

    [Fact]
    public async Task Block_factories_are_read_once_per_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = await rig.OpenBlockScopeAsync();
        var second = await rig.OpenBlockScopeAsync();

        var one = await rig.OutputsAsync(first, Request("pool-fixture.counting"));
        var two = await rig.OutputsAsync(first, Request("pool-fixture.counting"));
        var three = await rig.OutputsAsync(second, Request("pool-fixture.counting"));

        two["Factory"].GetInt64().Should().Be(one["Factory"].GetInt64());
        three["Factory"].GetInt64().Should().Be(one["Factory"].GetInt64());
        new[] { one["Block"].GetInt64(), two["Block"].GetInt64(), three["Block"].GetInt64() }.Distinct().Should().HaveCount(3, "every execution creates its own block");
    }

    [Fact]
    public async Task A_newer_context_reads_its_own_block_factories()
    {
        await using var rig = await PoolRig.StartAsync();
        var old = await rig.OpenBlockScopeAsync("sha-old");
        var oldFactory = (await rig.OutputsAsync(old, Request("pool-fixture.counting")))["Factory"].GetInt64();
        var newer = await rig.OpenBlockScopeAsync("sha-new");

        var newFactory = (await rig.OutputsAsync(newer, Request("pool-fixture.counting")))["Factory"].GetInt64();

        newFactory.Should().Be(1, "the new context counts its own factories");
        (await rig.OutputsAsync(old, Request("pool-fixture.counting")))["Factory"].GetInt64().Should().Be(oldFactory);
    }

    [Fact]
    public async Task A_retired_context_is_collected_though_its_blocks_ran()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var old = await rig.OpenBlockScopeAsync("sha-old");
        await rig.OutputsAsync(old, Request("pool-fixture.counting"));
        await rig.OutputsAsync(old, Request("pool-fixture.probe", ("Text", "\"a\"")));
        var newer = await rig.OpenBlockScopeAsync("sha-new");

        await rig.CloseScopeAsync(old);

        rig.Types.ContextCount.Should().Be(1);
        CollectionOf(created[0]).Should().BeTrue("nothing the pool keeps for a block holds the retired context");
        (await rig.OutputsAsync(newer, Request("pool-fixture.counting")))["Factory"].GetInt64().Should().Be(1);
    }

    private static IReadOnlyDictionary<string, string> Report(IReadOnlyDictionary<string, System.Text.Json.JsonElement> outputs) =>
        outputs["Report"].EnumerateObject().ToDictionary(member => member.Name, member => member.Value.GetString()!);

    private static string JsonOf(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool CollectionOf(WeakReference context)
    {
        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !context.IsAlive;
    }
}

[Collection(Loading.PoolBlockMarksCollection.Name)]
public sealed class BlockTypeEndpointsMarkTests
{
    [Fact]
    public async Task A_registration_that_throws_while_its_blocks_are_read_is_factory_failed_and_read_again_next_time()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();
        Environment.SetEnvironmentVariable(PluginForPoolMarks.Listing, "set");
        try
        {
            var failure = await rig.FailureAsync(binding, Request("pool-fixture.counting"));

            failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
            failure.Message.Should().Contain("PoolBlockListingRegistration");
        }
        finally
        {
            Environment.SetEnvironmentVariable(PluginForPoolMarks.Listing, null);
        }

        var again = await rig.OutputsAsync(binding, Request("pool-fixture.counting"));
        var cached = await rig.OutputsAsync(binding, Request("pool-fixture.counting"));

        cached["Factory"].GetInt64().Should().Be(again["Factory"].GetInt64());
    }

    private static class PluginForPoolMarks
    {
        public const string Listing = "POOL_BLOCK_LISTING_MARK";
    }
}

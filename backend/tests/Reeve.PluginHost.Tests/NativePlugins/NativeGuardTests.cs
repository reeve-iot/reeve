using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class NativeGuardTests : IPoolCaller, IInstanceCalls, IPoolOutputs, IBindingHomes
{
    private const string TypeId = "sonoff";

    private static readonly JsonTypeInfo<JsonElement> Json = LinkJson.Default.JsonElement;
    private static readonly PoolCallOptions OfType = new(Owner: PoolOwners.Type(TypeId));

    private readonly Guid own = Guid.NewGuid();
    private readonly Guid sibling = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private readonly Guid binding = Guid.NewGuid();
    private readonly NativeGuard guard;
    private readonly List<PoolCallOptions> options = [];
    private readonly List<Guid> lent = [];
    private readonly TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> passed = [];

    public NativeGuardTests()
    {
        guard = new NativeGuard(TypeId, new LinkedServices(this, this, this, null!, this, NullLoggerFactory.Instance));
        guard.Admit(own);
        guard.AdmitBinding(binding);
    }

    [Theory]
    [InlineData("""{"instanceId":"OWN"}""", true)]
    [InlineData("""{"subjectId":"OWN","other":"OTHER"}""", true)]
    [InlineData("""{"instanceId":"OTHER"}""", false)]
    [InlineData("""{"InstanceID":"OTHER"}""", false)]
    [InlineData("""{"instanceId":"OWN","InstanceId":"OTHER"}""", false)]
    [InlineData("""{"instanceId":"OWN","instanceId":"OTHER"}""", false)]
    [InlineData("""{"instanceId":7}""", false)]
    [InlineData("""{"pluginTypeId":"shelly"}""", false)]
    [InlineData("""["OWN"]""", false)]
    public async Task A_host_call_passes_only_for_a_subject_of_the_process(string request, bool passes)
    {
        await ExpectAsync(passes, "host.settings.get", () => guard.Services.Host.CallAsync("host.settings.get", Element(request), Json, Json, OfType, CancellationToken.None));
    }

    public static TheoryData<string, bool, Func<NativeGuardTests, PoolCallOptions>> Ways() => new()
    {
        { "an instance", true, test => OfType with { Owner = PoolOwners.Instance(test.own), Lane = PoolOwners.Lane(test.own), Route = new PoolRoute.Instance(test.own) } },
        { "a scope", true, test => OfType with { Lane = PoolOwners.Lane(test.binding), Route = new PoolRoute.Binding(test.binding) } },
        { "a viewer", true, test => OfType with { Owner = PoolOwners.Instance(test.own), Lane = PoolOwners.Lane(test.binding), Route = new PoolRoute.Binding(test.binding, "replica-b") } },
        { "a replica", true, test => OfType with { Owner = PoolOwners.Instance(test.own), Route = new PoolRoute.Replica("replica-a") } },
        { "work", true, _ => OfType with { Owner = PoolOwners.TypeWork(TypeId, PoolWork.ScriptTriggers), Work = PoolWork.ScriptTriggers } },
        { "no owner", false, _ => OfType with { Owner = null } },
        { "an invented owner", false, _ => OfType with { Owner = "type:sonoff-2" } },
        { "the owner of another instance", false, test => OfType with { Owner = PoolOwners.Instance(test.other) } },
        { "invented work", false, _ => OfType with { Owner = PoolOwners.TypeWork(TypeId, "mine"), Work = "mine" } },
        { "work of an invented owner", false, _ => OfType with { Owner = "type:sonoff/other", Work = PoolWork.ScriptTriggers } },
        { "an owner of work without the work", false, _ => OfType with { Owner = PoolOwners.TypeWork(TypeId, PoolWork.ScriptTriggers) } },
        { "the lane of another", false, test => OfType with { Lane = PoolOwners.Lane(test.other) } },
        { "the route of another instance", false, test => OfType with { Route = new PoolRoute.Instance(test.other) } },
        { "the route of another binding", false, test => OfType with { Route = new PoolRoute.Binding(test.other), Lane = PoolOwners.Lane(test.other) } },
    };

    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    public async Task A_host_call_of_a_class_the_plugin_may_not_choose_goes_out_as_an_ordinary_call(int callClass)
    {
        await ExpectAsync(true, "host.settings.get", () => guard.Services.Host.CallAsync("host.settings.get", Element("""{"instanceId":"OWN"}"""), Json, Json, OfType with { Class = (PoolCallClass)callClass }, CancellationToken.None));

        options.Should().ContainSingle().Which.Class.Should().Be(PoolCallClass.Normal);
    }

    [Fact]
    public async Task A_host_call_of_the_workload_answers_work_of_its_own_instance_passes()
    {
        var way = OfType with { Owner = PoolOwners.Work(PoolOwners.Instance(own), "workload-answers"), Work = "workload-answers" };

        await ExpectAsync(true, "host.workloads.send-await", () => guard.Services.Host.CallAsync("host.workloads.send-await", Element("""{"instanceId":"OWN"}"""), Json, Json, way, CancellationToken.None));

        options.Should().ContainSingle().Which.Work.Should().Be("workload-answers");
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_host_call_takes_the_place_of_its_own_subject_only(string what, bool passes, Func<NativeGuardTests, PoolCallOptions> way)
    {
        await ExpectAsync(passes, "host.settings.get", () => guard.Services.Host.CallAsync("host.settings.get", Element("""{"instanceId":"OWN"}"""), Json, Json, way(this), CancellationToken.None));

        options.Should().HaveCount(passes ? 1 : 0, what);
    }

    [Fact]
    public async Task A_plugin_has_only_a_part_of_the_urgent_calls_at_a_time()
    {
        var waiting = Enumerable.Range(0, NativeGuard.MaxUrgent + 1).Select(_ => UrgentAsync("host.waits")).ToList();

        options.Count(static sent => sent.Class == PoolCallClass.Urgent).Should().Be(NativeGuard.MaxUrgent);
        options[^1].Class.Should().Be(PoolCallClass.Normal);

        answer.SetResult();
        await Task.WhenAll(waiting);
        await UrgentAsync("host.settings.get");
        options[^1].Class.Should().Be(PoolCallClass.Urgent);

        Task UrgentAsync(string target) => guard.Services.Host.CallAsync(target, Element("""{"instanceId":"OWN"}"""), Json, Json, OfType with { Class = PoolCallClass.Urgent }, CancellationToken.None);
    }

    [Theory]
    [InlineData(FlowTargets.InstanceActionSubmit)]
    [InlineData(FlowTargets.InstanceRepairSubmit)]
    public async Task A_step_for_an_instance_names_a_scope_of_the_process(string target)
    {
        await ExpectAsync(true, target, () => StepAsync(binding));
        await ExpectAsync(false, target, () => StepAsync(other));

        Task StepAsync(Guid scope) => guard.Services.Instances.CallAsync(own, target, NativeSteps.Submit(target, own, scope), Json, Json, null, CancellationToken.None);
    }

    [Fact]
    public async Task Only_homes_of_the_own_bindings_are_lent_and_told()
    {
        guard.Services.Homes.Lend(binding, "replica-a", null).Dispose();
        guard.Services.Homes.Lend(other, "replica-a", null).Dispose();
        lent.Should().Equal(binding);

        (await guard.Services.Homes.HomeAsync(binding, CancellationToken.None)).Should().Be(new BindingHome("replica-a", null));
        await ExpectAsync(false, LinkTargets.Home, () => guard.Services.Homes.HomeAsync(other, CancellationToken.None));

        guard.DismissBinding(binding);
        await ExpectAsync(false, LinkTargets.Home, () => guard.Services.Homes.HomeAsync(binding, CancellationToken.None));
    }

    [Fact]
    public async Task A_subject_that_two_uses_share_is_known_until_both_have_ended()
    {
        guard.Admit(own);

        guard.Dismiss(own);
        await ExpectAsync(true, "host.cache.get", HostAsync);
        guard.Dismiss(own);
        await ExpectAsync(false, "host.cache.get", HostAsync);

        Task HostAsync() => guard.Services.Host.CallAsync("host.cache.get", Element("""{"instanceId":"OWN"}"""), Json, Json, OfType, CancellationToken.None);
    }

    [Theory]
    [InlineData("OWN", FlowTargets.InstanceRepairStart, true)]
    [InlineData("SIBLING", SinkTargets.Notify, true)]
    [InlineData("SIBLING", SinkTargets.TestNotify, true)]
    [InlineData("SIBLING", FlowTargets.InstanceActionSubmit, false)]
    [InlineData("OTHER", SinkTargets.Notify, false)]
    public async Task Another_instance_is_reached_only_as_an_output_of_the_same_type(string instance, string target, bool passes)
    {
        await ExpectAsync(passes, target, () => guard.Services.Instances.CallAsync(Guid.Parse(Named(instance)), target, Element("{}"), Json, Json, null, CancellationToken.None));
    }

    [Theory]
    [InlineData(TypeId, true)]
    [InlineData("shelly", false)]
    public async Task Only_the_outputs_of_the_own_type_are_listed(string pluginTypeId, bool passes)
    {
        await ExpectAsync(passes, "outputs", () => guard.Services.Outputs.ListAsync(pluginTypeId, CancellationToken.None));
    }

    Task<TResponse> IPoolCaller.CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken)
    {
        this.options.Add(options);
        return target == "host.waits" ? WaitAsync<TResponse>() : Passed<TResponse>(target);
    }

    Task<TResponse> IInstanceCalls.CallAsync<TRequest, TResponse>(Guid instanceId, string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, TimeSpan? deadline, CancellationToken cancellationToken) =>
        Passed<TResponse>(target);

    Task<IReadOnlyList<PoolOutput>> IPoolOutputs.ListAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        passed.Add("outputs");
        return Task.FromResult<IReadOnlyList<PoolOutput>>([new PoolOutput(sibling, true, new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch))]);
    }

    IDisposable IBindingHomes.Lend(Guid bindingId, string homeReplicaId, string? incarnation)
    {
        lent.Add(bindingId);
        return new MemoryStream();
    }

    Task<BindingHome?> IBindingHomes.HomeAsync(Guid bindingId, CancellationToken cancellationToken) =>
        Task.FromResult<BindingHome?>(new BindingHome("replica-a", null));

    private async Task<TResponse> WaitAsync<TResponse>()
    {
        await answer.Task;
        return default!;
    }

    private async Task ExpectAsync(bool passes, string target, Func<Task> call)
    {
        passed.Clear();
        if (passes)
        {
            await call();
            passed.Should().Contain(target);
        }
        else
        {
            (await call.Should().ThrowAsync<PoolCallException>()).WithMessage("*does not run in its process*");
            passed.Should().NotContain(target);
        }
    }

    private Task<TResponse> Passed<TResponse>(string target)
    {
        passed.Add(target);
        return Task.FromResult(default(TResponse)!);
    }

    private JsonElement Element(string text) => JsonDocument.Parse(Named(text)).RootElement;

    private string Named(string text) =>
        text.Replace("OWN", own.ToString(), StringComparison.Ordinal).Replace("SIBLING", sibling.ToString(), StringComparison.Ordinal).Replace("OTHER", other.ToString(), StringComparison.Ordinal);
}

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

public sealed class NativeGuardTests : IPoolCaller, IInstanceCalls, IPoolOutputs
{
    private const string TypeId = "sonoff";

    private static readonly JsonTypeInfo<JsonElement> Json = LinkJson.Default.JsonElement;

    private readonly Guid own = Guid.NewGuid();
    private readonly Guid sibling = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private readonly NativeGuard guard;
    private readonly List<string> passed = [];

    public NativeGuardTests()
    {
        guard = new NativeGuard(TypeId, new LinkedServices(this, this, this, null!, null!, NullLoggerFactory.Instance));
        guard.Admit(own);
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
        await ExpectAsync(passes, "host.settings.get", () => guard.Services.Host.CallAsync("host.settings.get", Element(request), Json, Json, default, CancellationToken.None));
    }

    [Fact]
    public async Task A_subject_that_two_uses_share_is_known_until_both_have_ended()
    {
        guard.Admit(own);

        guard.Dismiss(own);
        await ExpectAsync(true, "host.cache.get", HostAsync);
        guard.Dismiss(own);
        await ExpectAsync(false, "host.cache.get", HostAsync);

        Task HostAsync() => guard.Services.Host.CallAsync("host.cache.get", Element("""{"instanceId":"OWN"}"""), Json, Json, default, CancellationToken.None);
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

    Task<TResponse> IPoolCaller.CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken) =>
        Passed<TResponse>(target);

    Task<TResponse> IInstanceCalls.CallAsync<TRequest, TResponse>(Guid instanceId, string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, TimeSpan? deadline, CancellationToken cancellationToken) =>
        Passed<TResponse>(target);

    Task<IReadOnlyList<PoolOutput>> IPoolOutputs.ListAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        passed.Add("outputs");
        return Task.FromResult<IReadOnlyList<PoolOutput>>([new PoolOutput(sibling, true, new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch))]);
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

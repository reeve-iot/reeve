using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal abstract class Side : IAsyncDisposable
{
    public const string PluginTypeId = "suite";

    public static readonly Guid InstanceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid BindingId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid ScopeId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    protected Side() => Host = new SuiteServices(() => InstancesOn ?? this);

    public SuiteServices Host { get; }

    public Side? InstancesOn { get; set; }

    public string[] Facades { get; set; } = [];

    public string[] Permissions { get; set; } = [];

    public PoolEgressSettings? Egress { get; set; }

    public IReadOnlyList<string> Lines => Host.Transcript.Lines;

    protected abstract string EntryPath { get; }

    protected virtual string? FilesDigest => null;

    public abstract Task<EnvelopeOutcome> SendAsync(string target, ReadOnlyMemory<byte> payload, IReadOnlyDictionary<string, string>? meta, CancellationToken cancellationToken);

    public abstract void Feed(FeedFrame frame);

    public abstract ValueTask DisposeAsync();

    public static Dictionary<string, string> Meta(Guid subject, Guid? binding = null) => new()
    {
        [PoolRequestMeta.Subject] = subject.ToString("N"),
        [PoolRequestMeta.Binding] = (binding ?? BindingId).ToString("N"),
        [PoolRequestMeta.Type] = PluginTypeId,
    };

    public async Task StartAsync(params (string Name, string Value)[] config)
    {
        await CreateAsync(config);
        await StartInstanceAsync();
    }

    public Task CreateAsync(params (string Name, string Value)[] config) =>
        CallAsync(
            LifecycleTargets.Create,
            new CreateInstanceRequest(InstanceId, BindingId, config.ToDictionary(pair => pair.Name, pair => pair.Value), Grant()),
            PoolPluginJson.Default.CreateInstanceRequest,
            PoolPluginJson.Default.CreateInstanceResponse);

    public Task StartInstanceAsync() =>
        CallAsync(LifecycleTargets.Start, new InstanceRef(InstanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.StartInstanceResponse);

    public Task StopAsync() =>
        CallAsync(LifecycleTargets.Stop, new InstanceRef(InstanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty);

    public Task DisposeInstanceAsync() =>
        CallAsync(LifecycleTargets.Dispose, new InstanceRef(InstanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty);

    public Task OpenScopeAsync(Guid? subject = null, Guid? binding = null) =>
        CallAsync(ScopeTargets.Open, new OpenScopeRequest(binding ?? BindingId, subject ?? ScopeId, Grant()), PoolPluginJson.Default.OpenScopeRequest, PoolProtocolJson.Default.PoolEmpty);

    public Task CloseScopeAsync(Guid? binding = null) =>
        CallAsync(ScopeTargets.Close, new ScopeRef(binding ?? BindingId), PoolPluginJson.Default.ScopeRef, PoolProtocolJson.Default.PoolEmpty);

    public async Task<TResponse?> CallAsync<TRequest, TResponse>(
        string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, CancellationToken cancellationToken = default, Guid? subject = null, Guid? binding = null)
    {
        Host.Transcript.Add($"call {target}");
        try
        {
            switch (await SendAsync(target, JsonSerializer.SerializeToUtf8Bytes(request, requestInfo), Meta(subject ?? InstanceId, binding), cancellationToken))
            {
                case EnvelopeOutcome.Ok ok:
                    Host.Transcript.Add($"answer {target} {SuiteServices.Text(JsonElement.Parse(ok.Payload.Span))}");
                    return JsonSerializer.Deserialize(ok.Payload.Span, responseInfo);
                case EnvelopeOutcome.Failed failed:
                    Host.Transcript.Add($"failure {target} {failed.Code}: {failed.Message} [{string.Join(", ", failed.Data.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"))}]");
                    return default;
                default:
                    throw new InvalidOperationException();
            }
        }
        catch (OperationCanceledException)
        {
            Host.Transcript.Add($"cancelled {target}");
            return default;
        }
    }

    public Task<HttpResponseWire?> HttpAsync(string path, string method = "GET", string? body = null) =>
        CallAsync(
            EndpointTargets.Handle,
            new HttpHandleRequest(InstanceId, new HttpRequestWire(method, path, null, new Dictionary<string, string>(), body)),
            PoolPluginJson.Default.HttpHandleRequest,
            PoolPluginJson.Default.HttpResponseWire);

    public Task<HttpResponseWire?> HostAsync(string operation, string request = "{}") =>
        HttpAsync($"/host/{operation}", "POST", request);

    public async Task WaitForAsync(string line)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!Lines.Any(seen => seen.Contains(line, StringComparison.Ordinal)))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), limit.Token);
        }
    }

    protected ScopeGrant Grant() =>
        new(PluginTypeId, EntryPath, "sha", "replica-a", Permissions, true, [], 0, Facades, Egress, 10_000, FilesDigest);
}

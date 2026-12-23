using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class SuiteServices : IPoolCaller, IPoolOutputs, IReplicaView, ILoggerFactory
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly ConcurrentDictionary<string, Func<JsonElement, CancellationToken, Task<object>>> answers = new();

    public SuiteServices(Func<Side> side) => Linked = new LinkedServices(this, new Instances(side, this), this, this, Homes, this);

    public Transcript Transcript { get; } = new();

    public Transcript LibraryLog { get; } = new();

    public BindingHomes Homes { get; } = new();

    public LinkedServices Linked { get; }

    public ConcurrentDictionary<string, IReadOnlyList<PoolOutput>> Outputs { get; } = new();

    public bool Complete => true;

    public IReadOnlyList<HostReplica> Live { get; set; } = [new HostReplica("replica-a", "1", null)];

    public void Answer(string target, Func<JsonElement, object> answer) => Answer(target, (request, _) => Task.FromResult(answer(request)));

    public void Answer(string target, Func<JsonElement, CancellationToken, Task<object>> answer) => answers[target] = answer;

    public async Task<TResponse> CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken)
    {
        var sent = JsonSerializer.SerializeToElement(request, requestInfo);
        Transcript.Add($"host {target} {Text(sent)}");
        await Task.Yield();
        var answer = answers.TryGetValue(target, out var scripted) ? await scripted(sent, cancellationToken) : new { };
        return JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(answer, JsonSerializerOptions.Web), responseInfo)!;
    }

    public Task<IReadOnlyList<PoolOutput>> ListAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        Task.FromResult(Outputs.GetValueOrDefault(pluginTypeId, []));

    public HostReplica? For(Guid instanceId) => ReplicaChoice.For(instanceId, Live, replica => replica.ReplicaId);

    public ILogger CreateLogger(string categoryName) => new Log(categoryName, this);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    public static string Text(JsonElement json) => JsonSerializer.Serialize(json, Readable);

    private sealed class Instances(Func<Side> side, SuiteServices host) : IInstanceCalls
    {
        public async Task<TResponse> CallAsync<TRequest, TResponse>(Guid instanceId, string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, TimeSpan? deadline, CancellationToken cancellationToken) =>
            host.answers.ContainsKey(target)
                ? await host.CallAsync(target, request, requestInfo, responseInfo, new PoolCallOptions(deadline), cancellationToken)
                : await side().SendAsync(target, JsonSerializer.SerializeToUtf8Bytes(request, requestInfo), Side.Meta(instanceId), cancellationToken) switch
                {
                    EnvelopeOutcome.Ok ok => JsonSerializer.Deserialize(ok.Payload.Span, responseInfo)!,
                    EnvelopeOutcome.Failed failed => throw failed.ToException(),
                    _ => throw new InvalidOperationException(),
                };
    }

    private sealed class Log(string category, SuiteServices host) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                var log = category.StartsWith("Plugin.", StringComparison.Ordinal) ? host.Transcript : host.LibraryLog;
                log.Add($"log {logLevel} {formatter(state, exception)}");
            }
        }
    }
}

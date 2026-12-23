using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Envelope;

internal interface IInstanceCalls
{
    const string SpecUnavailable = "instance_spec_unavailable";

    Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken);
}

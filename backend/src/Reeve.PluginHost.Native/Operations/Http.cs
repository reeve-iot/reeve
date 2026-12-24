using Reeve.PluginAbstractions;
using Reeve.PluginNative;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;

namespace Reeve.PluginHost.Native;

internal sealed class HttpOperations : OperationGroup
{
    public override void Register(OperationRegistry operations) =>
        operations.Answered(NativeOperations.HttpRequest, InstanceContracts.HttpEndpoint);
}

internal sealed partial class NativePlugin : IHttpEndpointPlugin
{
    public Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct) =>
        AskAsync(NativeOperations.HttpRequest, request, ct);
}

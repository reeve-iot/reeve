using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Link;

internal sealed class LinkedInstanceCalls(FrameLink link) : IInstanceCalls
{
    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken) =>
        await link.CallAsync(
            LinkTargets.InstanceCall,
            new LinkInstanceCall(instanceId, target, JsonSerializer.SerializeToElement(request, requestInfo), deadline),
            LinkJson.Default.LinkInstanceCall,
            responseInfo,
            new PoolCallOptions(deadline),
            cancellationToken).ConfigureAwait(false);
}

internal sealed class LinkedOutputs(FrameLink link) : IPoolOutputs
{
    public Task<IReadOnlyList<PoolOutput>> ListAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        link.CallAsync(
            LinkTargets.Outputs,
            new LinkOutputsRequest(pluginTypeId),
            LinkJson.Default.LinkOutputsRequest,
            LinkJson.Default.IReadOnlyListPoolOutput,
            new PoolCallOptions(PoolDeadlines.Call),
            cancellationToken);
}

internal sealed class LinkedBindingHomes(FrameLink link) : IBindingHomes
{
    public IDisposable Lend(Guid bindingId, string homeReplicaId, string? incarnation)
    {
        var loan = new LinkLoan(Guid.NewGuid(), bindingId, homeReplicaId, incarnation);
        link.Post(LinkTargets.Lend, JsonSerializer.SerializeToUtf8Bytes(loan, LinkJson.Default.LinkLoan));
        return new Loan(link, loan.LoanId);
    }

    public async Task<BindingHome?> HomeAsync(Guid bindingId, CancellationToken cancellationToken) =>
        (await link.CallAsync(
            LinkTargets.Home,
            new LinkHomeRequest(bindingId),
            LinkJson.Default.LinkHomeRequest,
            LinkJson.Default.LinkHome,
            new PoolCallOptions(PoolDeadlines.Call),
            cancellationToken).ConfigureAwait(false)).Home;

    private sealed class Loan(FrameLink link, Guid loanId) : IDisposable
    {
        private int returned;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref returned, 1) == 0)
            {
                link.Post(LinkTargets.Return, JsonSerializer.SerializeToUtf8Bytes(new LinkReturn(loanId), LinkJson.Default.LinkReturn));
            }
        }
    }
}

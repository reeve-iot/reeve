using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Changes;

internal sealed class ChangeCatalogueStartupValidator(IServiceScopeFactory scopes) : IAsyncStartupValidator
{
    public async Task ValidateAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var faults = ChangeCatalogue.Product.Faults(
        [
            services.GetRequiredService<ReeveDbContext>().Model,
            services.GetRequiredService<WorkflowDbContext>().Model,
            services.GetRequiredService<WorkloadsDbContext>().Model,
        ]);
        if (faults.Count > 0)
        {
            throw new InvalidOperationException(string.Join(' ', faults));
        }
    }
}

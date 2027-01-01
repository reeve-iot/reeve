using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Infrastructure.Changes;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

internal sealed class WorkflowContextInterceptors(IEnumerable<IInterceptor> interceptors)
    : IWorkflowDbContextConfigurator
{
    public void Configure(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseChangeUpsertRunner();
        var registered = interceptors.ToArray();
        if (registered.Length > 0)
        {
            optionsBuilder.AddInterceptors(registered);
        }
    }
}

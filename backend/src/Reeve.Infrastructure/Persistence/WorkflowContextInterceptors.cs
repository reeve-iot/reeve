using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Infrastructure.Configuration.Watching;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

internal sealed class WorkflowContextInterceptors(IEnumerable<IInterceptor> interceptors)
    : IWorkflowDbContextConfigurator
{
    public void Configure(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseConfigUpsertRunner();
        var registered = interceptors.ToArray();
        if (registered.Length > 0)
        {
            optionsBuilder.AddInterceptors(registered);
        }
    }
}

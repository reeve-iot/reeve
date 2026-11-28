using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

internal sealed class WorkflowContextInterceptors(IEnumerable<IInterceptor> interceptors, IServiceProvider services)
    : IWorkflowDbContextConfigurator
{
    public void Configure(DbContextOptionsBuilder optionsBuilder)
    {
        var registered = interceptors.ToArray();
        if (registered.Length > 0)
        {
            optionsBuilder.AddInterceptors(registered);
        }

        optionsBuilder.UseReeveClusterCapture(services);
    }
}

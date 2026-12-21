using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.BackendCluster;

public interface IApplicationScopes
{
    AsyncServiceScope Open();
}

internal sealed class ApplicationScopes(IServiceScopeFactory scopes) : IApplicationScopes
{
    public AsyncServiceScope Open() => scopes.CreateAsyncScope();
}

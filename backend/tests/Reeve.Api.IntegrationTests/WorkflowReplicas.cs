using System.Data.Common;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Api.IntegrationTests;

internal static class WorkflowReplicas
{
    public static WebApplicationFactory<Program> ReplicaWith(
        this ReeveApiFactory factory, CompileGate gate, params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var registered = services.Last(d => d.ServiceType == typeof(IWorkflowCompilationStore));
            services.RemoveAll<IWorkflowCompilationStore>();
            services.AddSingleton<IWorkflowCompilationStore>(provider => new GatedCompilationStore(
                (IWorkflowCompilationStore)(registered.ImplementationInstance
                    ?? registered.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!)),
                gate));
            foreach (var interceptor in interceptors)
                services.AddSingleton(interceptor);
        }));
}

internal sealed class CompileGate
{
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim reached = new(0, 1);
    private int armed;

    public SemaphoreSlim Reached => reached;

    public void Arm() => Volatile.Write(ref armed, 1);

    public void Release() => released.TrySetResult();

    public async Task PassAsync()
    {
        if (Interlocked.Exchange(ref armed, 0) == 0)
            return;
        reached.Release();
        await released.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }
}

internal sealed class GatedCompilationStore(IWorkflowCompilationStore inner, CompileGate gate) : IWorkflowCompilationStore
{
    public async Task<CompilationVerdict?> FindAsync(
        Guid workflowVersionId, string definitionDigest, string dependencyHash, CancellationToken cancellationToken)
    {
        await gate.PassAsync();
        return await inner.FindAsync(workflowVersionId, definitionDigest, dependencyHash, cancellationToken);
    }

    public Task SaveAsync(CompilationVerdict verdict, CancellationToken cancellationToken) =>
        inner.SaveAsync(verdict, cancellationToken);

    public Task<int> DeleteStaleAsync(
        IReadOnlyCollection<CompilationKey> current, TimeSpan olderThan, CancellationToken cancellationToken) =>
        inner.DeleteStaleAsync(current, olderThan, cancellationToken);
}

internal sealed class PromoteFault : DbCommandInterceptor
{
    private int armed;

    public void Arm() => Volatile.Write(ref armed, 1);

    public void Disarm() => Volatile.Write(ref armed, 0);

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        ThrowOnPromote(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ThrowOnPromote(command);
        return ValueTask.FromResult(result);
    }

    private void ThrowOnPromote(DbCommand command)
    {
        var sql = StatementAfterTags(command.CommandText);
        if (Volatile.Read(ref armed) == 1 && sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("current_version_id") && sql.Contains("draft_version_id") && sql.Contains("revision"))
            throw new InvalidOperationException("Injected: the promote's statement failed.");
    }

    private static string StatementAfterTags(string sql) =>
        string.Join('\n', sql.Split('\n').SkipWhile(line => line.TrimStart().StartsWith("--", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(line))).TrimStart();
}

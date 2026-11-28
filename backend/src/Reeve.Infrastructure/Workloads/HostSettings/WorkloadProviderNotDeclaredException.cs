using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadProviderNotDeclaredException(WorkloadProviderId provider, IReadOnlyCollection<WorkloadProviderId> declared)
    : Exception($"The '{provider}' provider cannot be selected: the deployment configuration declares only {Describe(declared)}.")
{
    public const string ErrorCode = "provider_not_declared";

    public WorkloadProviderId Provider { get; } = provider;

    public IReadOnlyCollection<WorkloadProviderId> Declared { get; } = declared;

    private static string Describe(IReadOnlyCollection<WorkloadProviderId> declared) =>
        declared.Count == 0 ? "no provider" : string.Join(", ", declared.Select(id => $"'{id}'"));
}

using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed record DeclarationRefusal(string Code, string Reason)
{
    public const string InvalidCode = "declaration_invalid";
}

public sealed class ManagedWorkloadJudgement(
    IServiceScopeFactory scopes,
    IWorkloadOrchestratorSettingsSource served)
{
    private static readonly string[] CodeOrder =
    [
        WorkloadSettingsBlockCodes.TargetNotConfigured,
        WorkloadSettingsBlockCodes.ProviderSwitchBlocked,
        WorkloadSettingsBlockCodes.ProviderInUse,
    ];

    public async Task<WorkloadSettingsVerdict> JudgeProvidersAsync(DeclaredWorkloadProviders candidate, CancellationToken cancellationToken)
    {
        var current = await served.GetAsync(cancellationToken).ConfigureAwait(false);
        var declared = new WorkloadOrchestratorSettings { Providers = ManagedWorkloadProjection.Entries(candidate) };
        return await JudgeAsync(
            current with
            {
                Providers = GatewayUrlsInDocument.Strip(declared).Providers,
                ConfiguredProviders = ManagedWorkloadProjection.ConfiguredProviders(candidate),
            },
            dropsFrom: current.ConfiguredProviders,
            listChanged: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkloadSettingsVerdict> JudgeSelectionAsync(DeclaredWorkloadOrchestrator candidate, CancellationToken cancellationToken)
    {
        var current = await served.GetAsync(cancellationToken).ConfigureAwait(false);
        return await JudgeAsync(
            current.WithSelection(ManagedWorkloadProjection.Selection(candidate)),
            dropsFrom: null,
            listChanged: false,
            cancellationToken).ConfigureAwait(false);
    }

    public static DeclarationRefusal? RefusalOf(WorkloadSettingsVerdict verdict)
    {
        if (verdict.IsApplicable) return null;
        var code = CodeOrder.FirstOrDefault(known => verdict.Blocks.Any(block => block.Code == known)) ?? verdict.Blocks[0].Code;
        return new DeclarationRefusal(code, string.Join(' ', verdict.Blocks.Where(block => block.Code == code).Select(block => block.Reason).Distinct()));
    }

    private async Task<WorkloadSettingsVerdict> JudgeAsync(
        WorkloadOrchestratorSettings proposed,
        IReadOnlyCollection<WorkloadProviderId>? dropsFrom,
        bool listChanged,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var judgedPart = listChanged
            ? new WorkloadOrchestratorSettings { Providers = proposed.Providers }
            : new WorkloadOrchestratorSettings().WithSelection(proposed.Selection());
        var problems = scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSettingsRules>().Validate(judgedPart);
        if (problems.Count > 0)
        {
            return new WorkloadSettingsVerdict
            {
                Blocks = [.. problems.Select(problem => new WorkloadSettingsBlock
                {
                    Code = DeclarationRefusal.InvalidCode,
                    Reason = problem.Message,
                    Provider = default,
                })],
            };
        }

        var verdict = await scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSettingsJudge>()
            .JudgeAsync(proposed, new WorkloadSettingsHostFacts(), cancellationToken).ConfigureAwait(false);
        if (listChanged)
            verdict = verdict with { Blocks = [.. verdict.Blocks, .. await DroppedInUseAsync(scope.ServiceProvider, proposed, dropsFrom, verdict, cancellationToken).ConfigureAwait(false)] };
        return verdict;
    }

    private static async Task<IReadOnlyList<WorkloadSettingsBlock>> DroppedInUseAsync(
        IServiceProvider services,
        WorkloadOrchestratorSettings proposed,
        IReadOnlyCollection<WorkloadProviderId>? servedSet,
        WorkloadSettingsVerdict verdict,
        CancellationToken cancellationToken)
    {
        var configured = servedSet ?? [.. services.GetRequiredService<ICompiledProviderCatalog>().GetProviders().Select(info => info.Provider)];
        var kept = proposed.ConfiguredProviders!;
        var dropped = configured.Where(provider => !kept.Contains(provider)
            && !verdict.Blocks.Any(block => block.Code == WorkloadSettingsBlockCodes.ProviderInUse && block.Provider == provider)).ToArray();
        if (dropped.Length == 0) return [];
        var instances = await services.GetRequiredService<IWorkloadInstanceRepository>().ListAllAsync(cancellationToken).ConfigureAwait(false);
        var retained = await services.GetRequiredService<IRetainedVolumeRepository>().ListActiveAsync(cancellationToken).ConfigureAwait(false);
        var blocks = new List<WorkloadSettingsBlock>();
        foreach (var provider in dropped)
        {
            var bound = instances.Where(instance => instance.Provider == provider).ToArray();
            var held = retained.Where(volume => volume.Provider == provider).ToArray();
            var isActive = provider == verdict.ActiveProvider;
            if (!isActive && bound.Length == 0 && held.Length == 0) continue;
            blocks.Add(new WorkloadSettingsBlock
            {
                Code = WorkloadSettingsBlockCodes.ProviderInUse,
                Provider = provider,
                Reason = $"Cannot drop the '{provider}' provider from the declared list: {Uses(isActive, bound, held)}",
                Instances = [.. bound.Select(instance => new WorkloadProviderSwitchBlocker { Id = instance.Id, GroupId = instance.GroupId, WorkloadId = instance.WorkloadId })],
                Volumes = [.. held.Select(volume => new WorkloadSettingsBlockingVolume
                {
                    Id = volume.Id,
                    GroupId = volume.GroupId,
                    WorkloadId = volume.WorkloadId,
                    VolumeId = volume.VolumeId,
                })],
            });
        }

        return blocks;
    }

    private static string Uses(bool isActive, WorkloadInstance[] bound, RetainedVolume[] held)
    {
        var uses = new List<string>();
        if (isActive) uses.Add("it is the active provider");
        if (bound.Length > 0) uses.Add($"{bound.Length} workload instance(s) ({string.Join(", ", bound.Select(i => $"{i.GroupId}/{i.WorkloadId}"))}) are bound to it");
        if (held.Length > 0) uses.Add($"{string.Join(", ", held.Select(v => $"{v.GroupId}/{v.WorkloadId}:{v.VolumeId}"))} are retained on it");
        return string.Join("; ", uses) + ".";
    }
}

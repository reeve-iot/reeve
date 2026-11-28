using Reeve.Application.Abstractions;

namespace Reeve.Application.Plugins.ConfigFlow;

public sealed record ConfigFlowState
{
    public required string FlowId { get; init; }
    public required string PluginTypeId { get; init; }
    public required string CurrentStepId { get; init; }
    public required Guid UserId { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }

    public ReplicaProcess? Owner { get; init; }

    public required Dictionary<string, Dictionary<string, object?>> StepAnswers { get; init; }

    public bool AllowBack { get; init; }

    public Dictionary<string, HashSet<string>>? SensitiveFieldsByStep { get; init; }

    public Dictionary<string, HashSet<string>>? OwnerEntryFieldsByStep { get; init; }

    public List<StepNavigationEntry>? StepHistory { get; init; }

    public string? CurrentStepMode { get; init; }

    public Guid? PendingPluginInstanceId { get; init; }

    public PendingOAuthTokens? OAuthTokens { get; init; }

    public string? OAuthTokensStepId { get; init; }

    public bool IsOptionsFlow { get; init; }

    public Guid? OptionsFlowInstanceId { get; init; }

    public bool IsActionFlow { get; init; }

    public Guid? ActionFlowInstanceId { get; init; }

    public string? ActionId { get; init; }
}

public sealed record StepNavigationEntry
{
    public required string StepId { get; init; }

    public required bool AllowBack { get; init; }

    public required DateTimeOffset EnteredAtUtc { get; init; }

    public string? Mode { get; init; }
}

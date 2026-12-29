namespace Reeve.Domain.Entities;

public enum HelperType
{
    Boolean = 0,

    Number = 1,

    Counter = 2,

    DateTime = 3,

    ExpressionDerived = 5,
}

public class HelperNotFoundDomainException(string message = "Helper not found.") : DomainException(message);
public class HelperInvalidNameDomainException(string message) : DomainException(message);
public class HelperInvalidValueDomainException(string message) : DomainException(message);
public class HelperNotACounterDomainException(string message = "Helper is not a counter.") : DomainException(message);
public class HelperLimitReachedDomainException(string message = "Helper limit reached.") : DomainException(message);
public class HelperDuplicateNameDomainException(string message = "Helper with the same name already exists in this scope.") : DomainException(message);

public sealed class HelperCycleDetectedException(string message, IReadOnlyList<string> cyclePath)
    : DomainException(message)
{
    public IReadOnlyList<string> CyclePath { get; } = cyclePath;
}

public sealed record HelperTypeChangeBlocker(string Code, string Subject, string Detail)
{
    public const string VersionDoesNotCompile = "version-does-not-compile";
    public const string UnfinishedRun = "unfinished-run";
    public const string SetHelperValueNode = "set-helper-value-node";
    public const string ReadingHelperDoesNotType = "reading-helper-does-not-type";
    public const string IncrementHelperNode = "increment-helper-node";
    public const string ReadingHelperHasNoResultType = "reading-helper-has-no-result-type";
    public const string UnreadableRunRow = "unreadable-run-row";
    public const string StateChangeTrigger = "state-change-trigger";
    public const string WaitForTriggerNode = "wait-for-trigger-node";
}

public sealed class HelperTypeChangeRefusedDomainException(string message, IReadOnlyList<HelperTypeChangeBlocker> blockers)
    : DomainException(message)
{
    public IReadOnlyList<HelperTypeChangeBlocker> Blockers { get; } = blockers;
}

public sealed class HelperExpressionDependency
{
    private HelperExpressionDependency() { }

    public HelperExpressionDependency(Guid id, Guid helperId, string dependencyKey, DateTimeOffset createdAtUtc)
    {
        if (id == Guid.Empty) throw new ArgumentException("Id is required.", nameof(id));
        if (helperId == Guid.Empty) throw new ArgumentException("HelperId is required.", nameof(helperId));
        if (string.IsNullOrWhiteSpace(dependencyKey))
            throw new ArgumentException("DependencyKey is required.", nameof(dependencyKey));

        Id = id;
        HelperId = helperId;
        DependencyKey = dependencyKey.Trim();
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid HelperId { get; private set; }

    public string DependencyKey { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public Helper? Helper { get; private set; }
}

public enum HelperEvaluationStatus
{
    Unknown = 0,

    Ok = 1,

    Null = 2,

    UnresolvedReference = 3,

    SyntaxError = 4,

    EvaluationError = 5,
}

public sealed class Helper
{
    private const long ValueVersionLeap = 1L << 20;

    private Helper() { }

    public Helper(
        Guid id,
        HelperType type,
        string name,
        string displayName,
        string valueJson,
        string configJson,
        Guid? attachedToLogicalDeviceId,
        Guid createdByUserId,
        DateTimeOffset createdAtUtc,
        string? resultType = null)
    {
        if (id == Guid.Empty) throw new ArgumentException("Id is required.", nameof(id));
        if (string.IsNullOrWhiteSpace(name)) throw new HelperInvalidNameDomainException("Name is required.");
        if (string.IsNullOrWhiteSpace(displayName)) throw new ArgumentException("Display name is required.", nameof(displayName));
        if (createdByUserId == Guid.Empty) throw new ArgumentException("Creator user id is required.", nameof(createdByUserId));

        Id = id;
        Type = type;
        Name = name.Trim();
        DisplayName = displayName.Trim();
        ValueJson = valueJson ?? string.Empty;
        ConfigJson = string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson;
        AttachedToLogicalDeviceId = attachedToLogicalDeviceId;
        CreatedByUserId = createdByUserId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
        ResultType = resultType;
    }

    public Guid Id { get; private set; }

    public HelperType Type { get; private set; }

    public string Name { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public string ValueJson { get; private set; } = null!;

    public string ConfigJson { get; private set; } = null!;

    public string? ExpressionBody { get; private set; }

    public string? ResultType { get; private set; }

    public int EvaluationDebounceMs { get; private set; } = 100;

    public HelperEvaluationStatus LastEvaluationStatus { get; private set; } = HelperEvaluationStatus.Unknown;

    public string? LastEvaluationDetail { get; private set; }

    public DateTimeOffset? LastEvaluationStatusChangedAtUtc { get; private set; }

    public Guid? AttachedToLogicalDeviceId { get; private set; }

    public LogicalDevice? AttachedToLogicalDevice { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public long ValueVersion { get; private set; }

    public void UpdateMetadata(string displayName, string configJson, DateTimeOffset updatedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(displayName)) throw new ArgumentException("Display name is required.", nameof(displayName));
        DisplayName = displayName.Trim();
        ConfigJson = string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetValue(string valueJson, DateTimeOffset updatedAtUtc)
    {
        ValueJson = valueJson ?? string.Empty;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetExpression(string? expressionBody, int evaluationDebounceMs, DateTimeOffset updatedAtUtc)
    {
        ExpressionBody = string.IsNullOrWhiteSpace(expressionBody) ? null : expressionBody.Trim();
        EvaluationDebounceMs = Math.Max(0, evaluationDebounceMs);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void DeclareResultType(string resultType, DateTimeOffset updatedAtUtc)
    {
        if (ResultType is not null)
            throw new InvalidOperationException("The helper already declares a result type.");
        ResultType = resultType;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void ChangeValueType(HelperType type, string valueJson, long heldVersion, DateTimeOffset updatedAtUtc)
    {
        if (!IsValueType(Type) || !IsValueType(type))
            throw new InvalidOperationException("Only a Boolean, Number, Counter or DateTime helper changes to another of these.");
        Type = type;
        ValueJson = valueJson;
        ValueVersion = heldVersion + ValueVersionLeap;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void ReplaceResultType(string resultType, long heldVersion, DateTimeOffset updatedAtUtc)
    {
        if (Type != HelperType.ExpressionDerived)
            throw new InvalidOperationException("Only an expression-derived helper has a result type.");
        ResultType = resultType;
        ValueJson = "null";
        ValueVersion = heldVersion + ValueVersionLeap;
        UpdatedAtUtc = updatedAtUtc;
    }

    public static bool IsValueType(HelperType type) =>
        type is HelperType.Boolean or HelperType.Number or HelperType.Counter or HelperType.DateTime;

    public bool RecordEvaluationOutcome(
        HelperEvaluationStatus status,
        string? detail,
        DateTimeOffset evaluatedAtUtc)
    {
        var normalisedDetail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim();
        if (LastEvaluationStatus == status && LastEvaluationDetail == normalisedDetail)
            return false;

        LastEvaluationStatus = status;
        LastEvaluationDetail = normalisedDetail;
        LastEvaluationStatusChangedAtUtc = evaluatedAtUtc;
        return true;
    }

    internal static Helper Hydrate(
        Guid id,
        HelperType type,
        string name,
        string displayName,
        string valueJson,
        string configJson,
        Guid? attachedToLogicalDeviceId,
        Guid createdByUserId,
        DateTimeOffset createdAtUtc,
        DateTimeOffset updatedAtUtc,
        string? expressionBody = null,
        int evaluationDebounceMs = 100,
        HelperEvaluationStatus lastEvaluationStatus = HelperEvaluationStatus.Unknown,
        string? lastEvaluationDetail = null,
        DateTimeOffset? lastEvaluationStatusChangedAtUtc = null,
        string? resultType = null)
    {
        return new Helper
        {
            Id = id,
            Type = type,
            Name = name,
            DisplayName = displayName,
            ValueJson = valueJson,
            ConfigJson = configJson,
            AttachedToLogicalDeviceId = attachedToLogicalDeviceId,
            CreatedByUserId = createdByUserId,
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc = updatedAtUtc,
            ExpressionBody = expressionBody,
            EvaluationDebounceMs = evaluationDebounceMs,
            LastEvaluationStatus = lastEvaluationStatus,
            LastEvaluationDetail = lastEvaluationDetail,
            LastEvaluationStatusChangedAtUtc = lastEvaluationStatusChangedAtUtc,
            ResultType = resultType,
        };
    }
}

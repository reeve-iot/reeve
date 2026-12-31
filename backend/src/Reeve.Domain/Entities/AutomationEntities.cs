using System.Linq.Expressions;

namespace Reeve.Domain.Entities;

public sealed class WorkflowEnabledState
{
    private WorkflowEnabledState() { }

    public WorkflowEnabledState(Guid workflowId, bool isEnabled)
    {
        WorkflowId = workflowId == Guid.Empty ? throw new ArgumentException("Workflow id is required.", nameof(workflowId)) : workflowId;
        IsEnabled = isEnabled;
    }

    public Guid WorkflowId { get; private set; }
    public bool IsEnabled { get; private set; }

    public void SetEnabled(bool enabled) => IsEnabled = enabled;
}

public sealed class AutomationFolder
{
    private AutomationFolder()
    {
    }

    public AutomationFolder(Guid id, string name, string? icon, string? color, Guid createdByUserId, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Folder id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        Icon = NormalizeOptional(icon);
        Color = NormalizeOptional(color);
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public string? Icon { get; private set; }

    public string? Color { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(string name, string? icon, string? color, DateTimeOffset updatedAtUtc)
    {
        Name = NormalizeRequired(name, nameof(name));
        Icon = NormalizeOptional(icon);
        Color = NormalizeOptional(color);
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public enum AutomationTriggerMatchMode
{
    Any = 0,

    All = 1,
}

public static class AutomationDisabledReasons
{
    public const string DeviceModel = "device model";

    public const string WorkflowInputsChanged = "workflow inputs changed";

    public const string DeviceRemoved = "device removed";

    public static string Describe(string? reason) => reason switch
    {
        DeviceModel => "a device it uses changed",
        DeviceRemoved => "a device it uses was removed",
        WorkflowInputsChanged => "its workflow's inputs changed",
        _ => "something it depends on changed",
    };

    public static string Explain(string? reason, string? detail) =>
        !string.IsNullOrWhiteSpace(detail) ? detail.Trim().TrimEnd('.') : Describe(reason);
}

public sealed class AutomationHold
{
    private const int DetailLength = 1024;

    private AutomationHold()
    {
    }

    public AutomationHold(Guid automationId, string reason, string? detail, DateTimeOffset placedAtUtc, string? inputsBaselineJson = null)
    {
        AutomationId = automationId == Guid.Empty ? throw new ArgumentException("Automation id is required.", nameof(automationId)) : automationId;
        Reason = string.IsNullOrWhiteSpace(reason) ? throw new ArgumentException("Reason is required.", nameof(reason)) : reason;
        Detail = BoundDetail(detail);
        PlacedAtUtc = placedAtUtc;
        InputsBaselineJson = inputsBaselineJson;
    }

    public Guid AutomationId { get; private set; }

    public string Reason { get; private set; } = null!;

    public string? Detail { get; private set; }

    public DateTimeOffset PlacedAtUtc { get; private set; }

    public string? InputsBaselineJson { get; private set; }

    public static string? BoundDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail) || detail.Length <= DetailLength) return string.IsNullOrWhiteSpace(detail) ? null : detail;
        var cut = DetailLength - 1;
        if (char.IsHighSurrogate(detail[cut - 1])) cut--;
        return detail[..cut] + "…";
    }
}

public static class AutomationRun
{
    public static readonly Expression<Func<Automation, bool>> Rule = automation => automation.IsEnabled && !automation.Holds.Any();

    private static readonly Func<Automation, bool> Compiled = Rule.Compile();

    public static bool RunsNow(Automation automationWithHolds) => Compiled(automationWithHolds);
}

public sealed class Automation
{
    private readonly List<AutomationTrigger> triggers = [];

    private readonly List<AutomationHold> holds = [];

    private Automation()
    {
    }

    public Automation(Guid id, string name, string? description, Guid workflowId,
        string? inputParametersJson,
        bool isEnabled, bool isDebugMode, Guid createdByUserId, DateTimeOffset createdAtUtc, Guid? folderId = null,
        AutomationTriggerMatchMode triggerMatchMode = AutomationTriggerMatchMode.Any)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Automation id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        Description = NormalizeOptional(description);
        FolderId = folderId;
        WorkflowId = workflowId == Guid.Empty ? throw new ArgumentException("Workflow id is required.", nameof(workflowId)) : workflowId;
        InputParametersJson = NormalizeOptional(inputParametersJson);
        IsEnabled = isEnabled;
        IsDebugMode = isDebugMode;
        TriggerMatchMode = triggerMatchMode;
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public string? Description { get; private set; }

    public Guid? FolderId { get; private set; }

    public AutomationFolder? Folder { get; private set; }

    public Guid WorkflowId { get; private set; }

    public string? InputParametersJson { get; private set; }

    public string? InputsBaselineJson { get; private set; }

    public bool IsEnabled { get; private set; }

    public DateTimeOffset? ModelDisabledAtUtc { get; private set; }

    public string? DisabledReason { get; private set; }

    public string? DisabledDetail { get; private set; }

    public bool? EnabledBeforeModelDisable { get; private set; }

    public bool ModelResumeEligible { get; private set; }

    public bool IsDebugMode { get; private set; }

    public AutomationTriggerMatchMode TriggerMatchMode { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public IReadOnlyCollection<AutomationTrigger> Triggers => triggers;

    public IReadOnlyCollection<AutomationHold> Holds => holds;

    public void Update(string name, string? description, Guid workflowId, string? inputParametersJson, DateTimeOffset updatedAtUtc, Guid? folderId = null,
        AutomationTriggerMatchMode? triggerMatchMode = null)
    {
        Name = NormalizeRequired(name, nameof(name));
        Description = NormalizeOptional(description);
        FolderId = folderId;
        var normalizedInputs = NormalizeOptional(inputParametersJson);
        if (workflowId != WorkflowId || normalizedInputs != InputParametersJson)
        {
            InputsBaselineJson = null;
        }

        WorkflowId = workflowId == Guid.Empty ? throw new ArgumentException("Workflow id is required.", nameof(workflowId)) : workflowId;
        InputParametersJson = normalizedInputs;
        if (triggerMatchMode.HasValue)
        {
            TriggerMatchMode = triggerMatchMode.Value;
        }
        ModelResumeEligible = false;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetEnabled(bool enabled, DateTimeOffset updatedAtUtc)
    {
        IsEnabled = enabled;
        ModelResumeEligible = false;
        if (enabled)
        {
            ModelDisabledAtUtc = null;
            EnabledBeforeModelDisable = null;
            DisabledReason = null;
            DisabledDetail = null;
            InputsBaselineJson = null;
        }
        UpdatedAtUtc = updatedAtUtc;
    }

    public void NoteTriggerEdited(DateTimeOffset now)
    {
        UpdatedAtUtc = now;
    }

    public bool DisableForDeviceModel(DateTimeOffset now, string? detail = null)
    {
        if (ModelDisabledAtUtc.HasValue)
        {
            return false;
        }

        var wasEnabled = IsEnabled;
        EnabledBeforeModelDisable = wasEnabled;
        IsEnabled = false;
        ModelDisabledAtUtc = now;
        UpdatedAtUtc = now;
        if (wasEnabled)
        {
            DisabledReason = AutomationDisabledReasons.DeviceModel;
            DisabledDetail = AutomationHold.BoundDetail(detail);
            ModelResumeEligible = true;
        }

        return wasEnabled;
    }

    public void RefreshModelDisableDetail(string? detail)
    {
        if (DisabledReason == AutomationDisabledReasons.DeviceModel)
        {
            DisabledDetail = AutomationHold.BoundDetail(detail);
        }
    }

    public bool DisableForRemovedDevice(DateTimeOffset now, string? detail = null)
    {
        if (DisabledReason == AutomationDisabledReasons.DeviceRemoved) return false;
        if (!IsEnabled && DisabledReason != AutomationDisabledReasons.DeviceModel) return false;
        IsEnabled = false;
        ModelDisabledAtUtc = null;
        EnabledBeforeModelDisable = null;
        ModelResumeEligible = false;
        DisabledReason = AutomationDisabledReasons.DeviceRemoved;
        DisabledDetail = AutomationHold.BoundDetail(detail);
        UpdatedAtUtc = now;
        return true;
    }

    public bool ResumeAfterDeviceRemoval(DateTimeOffset now)
    {
        if (DisabledReason != AutomationDisabledReasons.DeviceRemoved || ModelDisabledAtUtc.HasValue) return false;
        IsEnabled = true;
        DisabledReason = null;
        DisabledDetail = null;
        UpdatedAtUtc = now;
        return true;
    }

    public void DisableForWorkflowInputs(DateTimeOffset now, string? previousDeclaredInputsJson, string? detail = null)
    {
        InputsBaselineJson = previousDeclaredInputsJson;
        IsEnabled = false;
        ModelDisabledAtUtc = null;
        EnabledBeforeModelDisable = null;
        DisabledReason = AutomationDisabledReasons.WorkflowInputsChanged;
        DisabledDetail = AutomationHold.BoundDetail(detail);
        ModelResumeEligible = false;
        UpdatedAtUtc = now;
    }

    public void ClearModelDisable()
    {
        ModelDisabledAtUtc = null;
        EnabledBeforeModelDisable = null;
        ModelResumeEligible = false;
        if (DisabledReason == AutomationDisabledReasons.DeviceModel)
        {
            DisabledReason = null;
            DisabledDetail = null;
        }
    }

    public void ResumeAfterModelDisable(DateTimeOffset now)
    {
        IsEnabled = true;
        DisabledReason = null;
        DisabledDetail = null;
        ModelDisabledAtUtc = null;
        EnabledBeforeModelDisable = null;
        ModelResumeEligible = false;
        UpdatedAtUtc = now;
    }

    public void ClearResumeMarker()
    {
        ModelResumeEligible = false;
    }

    public void RewriteInputsForHost(string? inputParametersJson, DateTimeOffset updatedAtUtc)
    {
        InputParametersJson = NormalizeOptional(inputParametersJson);
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetDebugMode(bool debugMode, DateTimeOffset updatedAtUtc)
    {
        IsDebugMode = debugMode;
        ModelResumeEligible = false;
        UpdatedAtUtc = updatedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class AutomationTrigger
{
    private AutomationTrigger()
    {
    }

    public AutomationTrigger(Guid id, Guid automationId, string triggerTypeId,
        string configurationJson, bool isEnabled, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Trigger id is required.", nameof(id)) : id;
        AutomationId = automationId == Guid.Empty ? throw new ArgumentException("Automation id is required.", nameof(automationId)) : automationId;
        TriggerTypeId = NormalizeRequired(triggerTypeId, nameof(triggerTypeId));
        ConfigurationJson = configurationJson ?? throw new ArgumentNullException(nameof(configurationJson));
        IsEnabled = isEnabled;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid AutomationId { get; private set; }

    public Automation Automation { get; private set; } = null!;

    public string TriggerTypeId { get; private set; } = null!;

    public string ConfigurationJson { get; private set; } = null!;

    public bool IsEnabled { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public void Update(string triggerTypeId, string configurationJson)
    {
        TriggerTypeId = NormalizeRequired(triggerTypeId, nameof(triggerTypeId));
        ConfigurationJson = configurationJson ?? throw new ArgumentNullException(nameof(configurationJson));
    }

    public void SetEnabled(bool enabled)
    {
        IsEnabled = enabled;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class WebhookInvocation
{
    private WebhookInvocation()
    {
    }

    public WebhookInvocation(Guid id, Guid ownerUserId, string webhookId, DateTimeOffset timestamp, string? headersJson,
        string? bodyJson, string? sourceIp, int statusCode, Guid? executionLogId)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Invocation id is required.", nameof(id)) : id;
        WebhookId = string.IsNullOrWhiteSpace(webhookId) ? throw new ArgumentException("Webhook id is required.", nameof(webhookId)) : webhookId;
        OwnerUserId = ownerUserId == Guid.Empty ? throw new ArgumentException("Owner user id is required.", nameof(ownerUserId)) : ownerUserId;
        Timestamp = timestamp;
        HeadersJson = headersJson;
        BodyJson = bodyJson;
        SourceIp = sourceIp;
        StatusCode = statusCode;
        ExecutionLogId = executionLogId;
    }

    public Guid Id { get; private set; }

    public string WebhookId { get; private set; } = null!;

    public Guid? OwnerUserId { get; private set; }

    public DateTimeOffset Timestamp { get; private set; }

    public string? HeadersJson { get; private set; }

    public string? BodyJson { get; private set; }

    public string? SourceIp { get; private set; }

    public int StatusCode { get; private set; }

    public Guid? ExecutionLogId { get; private set; }
}

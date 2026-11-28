using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

internal sealed class FlowAnswerProtector
{
    private const string DataProtectorPurpose = "Reeve.ConfigFlow.Answers";
    internal const string EncryptedPrefix = "enc:";

    internal const string JsonElementMarker = "j:";

    internal const string ClientValueAnswerField = "value";

    private readonly IDataProtector dataProtector;
    private readonly IKnownSecretRegistry knownSecrets;
    private readonly ILogger logger;
    private readonly string flowKind;

    public FlowAnswerProtector(
        IDataProtectionProvider dataProtectionProvider, IKnownSecretRegistry knownSecrets, ILogger logger, string flowKind)
    {
        dataProtector = dataProtectionProvider.CreateProtector(DataProtectorPurpose);
        this.knownSecrets = knownSecrets;
        this.logger = logger;
        this.flowKind = flowKind;
    }

    internal static HashSet<string> OwnerEntryFieldNames(ConfigFlowStep step) =>
        step.Mode != ConfigFlowStepMode.Form || step.Fields is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(
                step.Fields
                    .Where(f => f.Type is PluginConfigFieldType.Text or PluginConfigFieldType.Password)
                    .Where(f => !SecretBearingFields.IsSecretField(f) || string.IsNullOrEmpty(f.DefaultValue))
                    .Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);

    internal static HashSet<string>? SecretFieldNames(ConfigFlowStep step)
    {
        if (step.Mode == ConfigFlowStepMode.ClientValue)
        {
            return new HashSet<string>([ClientValueAnswerField], StringComparer.OrdinalIgnoreCase);
        }

        return step.Fields is null
            ? null
            : new HashSet<string>(
                step.Fields.Where(SecretBearingFields.IsSecretField).Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);
    }

    internal IReadOnlyDictionary<string, object?> DecryptAnswers(
        IReadOnlyDictionary<string, object?> answers, Guid? instanceId = null, string? flowId = null)
    {
        var decrypted = new Dictionary<string, object?>(answers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in answers)
        {
            decrypted[key] = DecryptValue(value, key, instanceId, flowId);
        }
        return decrypted;
    }

    private object? DecryptValue(object? value, string fieldName, Guid? instanceId, string? flowId)
    {
        if (FlowAnswerValue.AsString(value) is { } text && text.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            return DecryptEnvelope(text, originalWasJsonElement: value is JsonElement, fieldName, instanceId, flowId);
        }
        return value;
    }

    private object? DecryptEnvelope(
        string envelope, bool originalWasJsonElement, string fieldName, Guid? instanceId, string? flowId)
    {
        var payload = envelope[EncryptedPrefix.Length..];
        var hasJsonMarker = payload.StartsWith(JsonElementMarker, StringComparison.Ordinal);
        if (hasJsonMarker)
        {
            payload = payload[JsonElementMarker.Length..];
        }
        if (string.IsNullOrEmpty(payload))
        {
            return hasJsonMarker || originalWasJsonElement
                ? (object?)JsonSerializer.SerializeToElement(string.Empty)
                : string.Empty;
        }
        try
        {
            var cleartext = dataProtector.Unprotect(payload);
            knownSecrets.Register($"{flowKind}:{flowId:D}:{instanceId:D}:{fieldName}", cleartext);
            if (hasJsonMarker)
            {
                using var doc = JsonDocument.Parse(cleartext);
                return doc.RootElement.Clone();
            }
            return cleartext;
        }
        catch (Exception)
        {
            logger.LogWarning("Could not decrypt sensitive field {FieldName} for pending plugin instance {InstanceId} in {FlowKind} {FlowId}; the flow must be restarted.", fieldName, instanceId, flowKind, flowId);
            throw new InvalidOperationException(
                $"Sensitive answer field '{fieldName}' for pending plugin instance {instanceId} cannot be decrypted. Restart the configuration flow.");
        }
    }

    internal Dictionary<string, object?> EncryptAnswers(IReadOnlyDictionary<string, object?> answers, IReadOnlyCollection<string> sensitiveFieldNames)
    {
        var sensitive = new HashSet<string>(sensitiveFieldNames, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, object?>(answers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in answers)
        {
            if (sensitive.Contains(key))
            {
                result[key] = EncryptValue(value);
            }
            else
            {
                result[key] = value;
            }
        }
        return result;
    }

    private object? EncryptValue(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string:
            case JsonElement { ValueKind: JsonValueKind.String }:
            {
                var raw = FlowAnswerValue.AsString(value);
                if (string.IsNullOrEmpty(raw)) return raw;
                knownSecrets.Register(raw);
                return $"{EncryptedPrefix}{dataProtector.Protect(raw)}";
            }
            case JsonElement je:
                switch (je.ValueKind)
                {
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                        return null;
                    default:
                        RegisterJsonSecrets(je);
                        return $"{EncryptedPrefix}{JsonElementMarker}{dataProtector.Protect(je.GetRawText())}";
                }
            default:
                return value;
        }
    }

    private void RegisterJsonSecrets(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
            knownSecrets.Register(element.GetString());
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RegisterJsonSecrets(item);
        else if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject()) RegisterJsonSecrets(property.Value);
    }
}

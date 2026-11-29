using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;

namespace Reeve.Infrastructure.Automations;

public sealed class TriggerConfigProtector
{
    private const string KeyDerivationPurpose = "Reeve.Automations.TriggerSecrets.v1";
    internal const string ProtectedPrefix = "enc:";

    private readonly IDataProtector protector;
    private readonly Func<TriggerPluginRegistry> registry;
    private readonly ILogger<TriggerConfigProtector> logger;
    private readonly IKnownSecretRegistry knownSecrets;

    internal TriggerConfigProtector(
        IDataProtectionProvider dataProtectionProvider,
        TriggerPluginRegistry registry,
        ILogger<TriggerConfigProtector> logger,
        IKnownSecretRegistry knownSecrets)
        : this(dataProtectionProvider, () => registry, logger, knownSecrets)
    {
    }

    public TriggerConfigProtector(
        IDataProtectionProvider dataProtectionProvider,
        Func<TriggerPluginRegistry> registry,
        ILogger<TriggerConfigProtector> logger,
        IKnownSecretRegistry knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        protector = dataProtectionProvider.CreateProtector(KeyDerivationPurpose);
        this.registry = registry;
        this.logger = logger;
        this.knownSecrets = knownSecrets;
    }

    public IReadOnlyCollection<string> SensitiveFieldNames(string triggerTypeId)
    {
        var factory = registry().Find(triggerTypeId);
        return factory is null
            ? []
            : factory.ConfigurationSchema.Where(f => f.Sensitive).Select(f => f.Name).ToArray();
    }

    internal string ProtectNew(string triggerTypeId, string configurationJson)
    {
        var names = SensitiveFieldNames(triggerTypeId);
        var obj = Parse(configurationJson, names);
        if (obj is null)
        {
            return configurationJson;
        }

        var changed = false;
        foreach (var name in names)
        {
            if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text))
            {
                RegisterSecret(name, text, null);
                obj[name] = ProtectedPrefix + protector.Protect(text);
                changed = true;
            }
        }

        return changed ? obj.ToJsonString() : configurationJson;
    }

    internal string ProtectEdited(Guid triggerId, string triggerTypeId, string configurationJson, string existingJson)
    {
        var names = SensitiveFieldNames(triggerTypeId);
        var incoming = Parse(configurationJson, names);
        var existing = Parse(existingJson, names);
        if (incoming is null)
        {
            return configurationJson;
        }

        var changed = false;
        foreach (var name in names)
        {
            if (incoming[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (text.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
                && existing?[name] is JsonValue prior
                && prior.TryGetValue<string>(out var priorText)
                && string.Equals(text, priorText, StringComparison.Ordinal))
            {
                if (!TryUnprotect(text, out _))
                {
                    logger.LogError(
                        "Sensitive field {Field} of trigger {TriggerId} ({TriggerType}) cannot be decrypted; the data-protection key may have been lost. The secret must be re-entered.",
                        name, triggerId, LogValue.Safe(triggerTypeId));
                    throw new ArgumentException(
                        $"Stored secret for trigger {triggerId} ({triggerTypeId}) could not be decrypted. Re-enter the secret before saving this trigger.",
                        nameof(configurationJson));
                }
                continue;
            }

            RegisterSecret(name, text, triggerId);
            incoming[name] = ProtectedPrefix + protector.Protect(text);
            changed = true;
        }

        return changed ? incoming.ToJsonString() : configurationJson;
    }

    private void RegisterSecret(string name, string value, Guid? triggerId)
    {
        if (triggerId is { } id)
            knownSecrets.Register($"trigger:{id:D}:{name}", value);
        else
            knownSecrets.Register(value);
    }

    public string Unprotect(string triggerTypeId, string configurationJson, Guid? triggerId = null)
    {
        return Unprotect(triggerTypeId, configurationJson, SensitiveFieldNames(triggerTypeId), triggerId);
    }

    internal string Unprotect(string triggerTypeId, string configurationJson, IReadOnlyCollection<string> names, Guid? triggerId = null)
    {
        var obj = Parse(configurationJson, names);
        if (obj is null)
        {
            return configurationJson;
        }

        var changed = false;
        foreach (var name in names)
        {
            if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text)
                && text.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            {
                if (TryUnprotect(text, out var plain))
                {
                    if (triggerId is { } id)
                        knownSecrets.Register($"trigger:{id:D}:{name}", plain);
                    else
                        knownSecrets.Register(plain);
                    obj[name] = plain;
                }
                else
                {
                    LogUnreadableEnvelope(name, triggerId, triggerTypeId);
                    obj[name] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                }
                changed = true;
            }
        }

        return changed ? obj.ToJsonString() : configurationJson;
    }

    private void LogUnreadableEnvelope(string field, Guid? triggerId, string triggerTypeId) =>
        logger.LogError(
            "Sensitive field {Field} of trigger {TriggerId} ({TriggerType}) begins with the reserved enc: prefix but this key ring cannot read it: the data-protection key was lost, or the value is plaintext that starts with enc:. The trigger fails closed until its secret is re-entered.",
            field, triggerId, triggerTypeId);

    private static JsonObject? Parse(string configurationJson, IReadOnlyCollection<string> names)
    {
        if (names.Count == 0 || string.IsNullOrWhiteSpace(configurationJson))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(configurationJson) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private bool TryUnprotect(string text, out string plain)
    {
        try
        {
            plain = protector.Unprotect(text[ProtectedPrefix.Length..]);
            return true;
        }
        catch (CryptographicException)
        {
            plain = string.Empty;
            return false;
        }
    }
}

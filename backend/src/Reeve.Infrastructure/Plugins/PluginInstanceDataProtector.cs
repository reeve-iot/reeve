using Microsoft.AspNetCore.DataProtection;
using Reeve.PluginAbstractions;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstanceDataProtector : IPluginDataProtector
{
    internal const string PurposePrefix = "Reeve.Plugin.";

    private readonly IDataProtector protector;
    private readonly IKnownSecretRegistry knownSecrets;

    public PluginInstanceDataProtector(IDataProtectionProvider provider, string pluginTypeId, Guid instanceId, IKnownSecretRegistry knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(pluginTypeId))
            throw new ArgumentException("Plugin type id is required.", nameof(pluginTypeId));
        if (instanceId == Guid.Empty)
            throw new ArgumentException("Instance id is required.", nameof(instanceId));

        protector = provider.CreateProtector(BuildPurpose(pluginTypeId, instanceId));
        this.knownSecrets = knownSecrets ?? throw new ArgumentNullException(nameof(knownSecrets));
    }

    internal static string BuildPurpose(string pluginTypeId, Guid instanceId)
        => $"{PurposePrefix}{pluginTypeId}.{instanceId:N}";

    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        Register(plaintext);
        return protector.Protect(plaintext);
    }

    public byte[] Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);
        var plaintext = protector.Unprotect(protectedData);
        Register(plaintext);
        return plaintext;
    }

    private void Register(byte[] bytes)
    {
        knownSecrets.Register(Convert.ToBase64String(bytes));
        try { knownSecrets.Register(new System.Text.UTF8Encoding(false, true).GetString(bytes)); }
        catch (System.Text.DecoderFallbackException) { }
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class WorkloadCommandPayloadProtector
{
    private const string KeyDerivationPurpose = "Reeve.Workloads.CommandPayloads.v1";
    private const string EnvelopePrefix = "enc:";

    private readonly IDataProtector protector;

    public WorkloadCommandPayloadProtector(IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        protector = dataProtectionProvider.CreateProtector(KeyDerivationPurpose);
    }

    public string? Protect(string? plaintext)
        => plaintext is null ? null : JsonSerializer.Serialize(EnvelopePrefix + protector.Protect(plaintext));

    public bool TryUnprotect(string? stored, out string? plaintext)
    {
        try
        {
            plaintext = Unprotect(stored);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            plaintext = null;
            return false;
        }
    }

    public string? Unprotect(string? stored)
    {
        if (stored is null)
        {
            return null;
        }

        string? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<string>(stored);
        }
        catch (JsonException)
        {
            envelope = null;
        }

        if (envelope is null || !envelope.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            throw new InvalidDataException("A workload command column does not hold a protected value.");
        }

        return protector.Unprotect(envelope[EnvelopePrefix.Length..]);
    }
}

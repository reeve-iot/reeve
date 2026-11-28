using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.Persistence;

public sealed class DataProtectionKekContext(
    IConfiguration configuration,
    ISecretResolver secretResolver,
    KnownSecretRegistry knownSecretRegistry)
{
    private readonly Dictionary<string, DataProtectionKek> knownKeys = new(StringComparer.Ordinal);
    private bool hasProviderReference;
    private readonly SemaphoreSlim initializeGate = new(1, 1);
    private bool initialized;
    private const int FetchTimeoutSeconds = 10;

    public DataProtectionKek? Current { get; private set; }
    private string? CurrentReference => configuration["DataProtection:KekSource"] == "reference" ? CurrentValue : null;
    private string? CurrentValue => configuration["DataProtection:Kek"];
    public bool IsConfigured => !string.IsNullOrWhiteSpace(CurrentValue);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (initialized) return;
        await initializeGate.WaitAsync(cancellationToken);
        try
        {
            if (initialized) return;
            if (configuration["DataProtection:SecretSettingsResolved"] != "true")
                throw new InvalidOperationException("Data-protection secret settings were not resolved by the host secret configuration layer.");
            if (!string.IsNullOrWhiteSpace(CurrentValue)) Current = await ReadSourceAsync(CurrentValue, CurrentReference is not null, cancellationToken);
            var previous = configuration["DataProtection:KekPrevious"];
            if (!string.IsNullOrWhiteSpace(previous))
            {
                var previousIsReference = configuration["DataProtection:KekPreviousSource"] == "reference";
                if (previousIsReference) hasProviderReference = true;
                var key = await ReadSourceAsync(previous, previousIsReference, cancellationToken);
                knownKeys[key.Version] = key;
                knownSecretRegistry.RegisterPermanent(Convert.ToBase64String(key.Key));
            }
            if (Current is not null)
            {
                knownKeys[Current.Version] = Current;
                knownSecretRegistry.RegisterPermanent(Convert.ToBase64String(Current.Key));
            }
            hasProviderReference |= CurrentReference is not null;
            initialized = true;
        }
        finally { initializeGate.Release(); }
    }

    public DataProtectionKek? Find(string version)
    {
        lock (knownKeys)
            if (knownKeys.TryGetValue(version, out var key)) return key;

        if (version.StartsWith("file:", StringComparison.Ordinal)) return null;

        if (!hasProviderReference) return null;
        var parsed = SecretReferenceParser.Parse(version);
        if (parsed.Version is null) throw new InvalidOperationException("The recorded data-protection KEK reference has no provider version.");
        var recordedReference = $"{parsed.ProviderId}:{parsed.Path}#{parsed.Key}";

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(FetchTimeoutSeconds));
        try
        {
            var value = secretResolver.ResolveAsync(version, timeout.Token).WaitAsync(timeout.Token).GetAwaiter().GetResult();
            var resolved = ParseKey(value.Value, $"{recordedReference}@{value.Version ?? "latest"}");
            if (resolved.Version != version) throw new InvalidOperationException($"Provider returned KEK version '{resolved.Version}' while '{version}' was requested.");
            lock (knownKeys) knownKeys[version] = resolved;
            knownSecretRegistry.RegisterPermanent(Convert.ToBase64String(resolved.Key));
            return resolved;
        }
        catch (Exception exception)
        {
            var reason = exception is SecretProviderException providerException
                ? $"{providerException.Kind}: {providerException.Message}" : exception.Message;
            throw new InvalidOperationException($"Could not resolve recorded data-protection KEK '{DataProtectionKekEnvelope.DescribeVersion(version)}': {reason}", exception);
        }
    }

    public IXmlEncryptor CreateEncryptor() => new DataProtectionKekXmlEncryptor(this);

    private async Task<DataProtectionKek> ReadSourceAsync(string source, bool isReference, CancellationToken cancellationToken)
    {
        if (!isReference) return ParseFileKey(source);
        var parsed = SecretReferenceParser.Parse(source);
        SecretValue value;
        try { value = await secretResolver.ResolveAsync(source, cancellationToken); }
        catch (SecretProviderException exception)
        {
            throw new InvalidOperationException($"Could not resolve data-protection KEK reference: {exception.Kind}: {exception.Message}", exception);
        }
        return ParseKey(value.Value, $"{parsed.ProviderId}:{parsed.Path}#{parsed.Key}@{value.Version ?? parsed.Version ?? "latest"}");
    }

    private static DataProtectionKek ParseFileKey(string value) => ParseKey(value, "file:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))));

    private static DataProtectionKek ParseKey(string value, string version)
    {
        byte[] key;
        try { key = Convert.FromBase64String(value); }
        catch (FormatException exception) { throw new InvalidOperationException("The data-protection KEK must be a base64-encoded 256-bit key.", exception); }
        if (key.Length != 32) throw new InvalidOperationException("The data-protection KEK must contain exactly 256 bits.");
        return new DataProtectionKek(version, key);
    }
}

public sealed class DataProtectionKekXmlEncryptor(DataProtectionKekContext context) : IXmlEncryptor
{
    public EncryptedXmlInfo Encrypt(System.Xml.Linq.XElement plaintextElement)
    {
        var kek = context.Current ?? throw new InvalidOperationException("DataProtection__Kek was not resolved before writing a key-ring entry.");
        return new EncryptedXmlInfo(DataProtectionKekEnvelope.Wrap(plaintextElement, kek), typeof(DataProtectionKekXmlDecryptor));
    }
}

public sealed class DataProtectionKekXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public const string RecordedTypeName = "Reeve.Infrastructure.Persistence.DataProtectionKekXmlDecryptor, Reeve.Infrastructure, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";

    public System.Xml.Linq.XElement Decrypt(System.Xml.Linq.XElement encryptedElement)
    {
        var context = services.GetRequiredService<DataProtectionKekContext>();
        return DataProtectionKekEnvelope.Unwrap(encryptedElement, context.Find);
    }
}

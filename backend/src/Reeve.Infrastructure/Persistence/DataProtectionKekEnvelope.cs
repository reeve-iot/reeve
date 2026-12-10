using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Reeve.Infrastructure.Persistence;

public sealed record DataProtectionKek(string Version, byte[] Key);

public static class DataProtectionKekEnvelope
{
    private const string VersionAttribute = "version";

    private static readonly XName EnvelopeName = XName.Get("encryptedDescriptor", "urn:reeve:dataprotection:kek:v1");
    private static byte[] AssociatedData(string keyId, string version) => Encoding.UTF8.GetBytes($"v1|{keyId}|{version}");

    public static XElement Wrap(XElement descriptor, DataProtectionKek kek, string keyId = "")
    {
        Validate(kek);
        if (IsWrapped(descriptor))
        {
            var existingVersion = (string?)FindEnvelope(descriptor)?.Attribute(VersionAttribute);
            if (existingVersion == kek.Version) return new XElement(descriptor);
            throw new InvalidOperationException("Descriptor is wrapped with another KEK; unwrap it before wrapping.");
        }

        var clear = Encoding.UTF8.GetBytes(descriptor.ToString(SaveOptions.DisableFormatting));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[clear.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(kek.Key, tag.Length)) aes.Encrypt(nonce, clear, cipher, tag, AssociatedData(keyId, kek.Version));
        CryptographicOperations.ZeroMemory(clear);
        var payload = new XElement(EnvelopeName,
            new XAttribute(VersionAttribute, kek.Version),
            new XAttribute("keyId", keyId),
            new XAttribute("nonce", Convert.ToBase64String(nonce)),
            new XAttribute("tag", Convert.ToBase64String(tag)),
            Convert.ToBase64String(cipher));
        return payload;
    }

    public static XElement Unwrap(XElement envelope, Func<string, DataProtectionKek?> keyForVersion, string? keyId = null)
    {
        if (!IsWrapped(envelope)) throw new InvalidOperationException("Data-protection descriptor is not KEK-wrapped.");
        var payload = FindEnvelope(envelope)!;
        var version = (string?)payload.Attribute(VersionAttribute) ?? throw new InvalidOperationException("Wrapped descriptor has no KEK version.");
        var recordedKeyId = (string?)payload.Attribute("keyId") ?? keyId ?? string.Empty;
        if (keyId is not null && recordedKeyId != keyId) throw new InvalidOperationException("The wrapped data-protection key id does not match its row.");
        var kek = keyForVersion(version) ?? throw Unavailable(version);
        Validate(kek);
        if (kek.Version != version) throw Unavailable(version);
        try
        {
            var clear = new byte[Convert.FromBase64String(payload.Value).Length];
            using (var aes = new AesGcm(kek.Key, 16))
                aes.Decrypt(Convert.FromBase64String((string)payload.Attribute("nonce")!), Convert.FromBase64String(payload.Value),
                    Convert.FromBase64String((string)payload.Attribute("tag")!), clear, AssociatedData(recordedKeyId, version));
            try { return XElement.Parse(Encoding.UTF8.GetString(clear)); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (CryptographicException exception)
        {
            throw new InvalidOperationException($"The KEK could not unwrap data-protection ring version '{DescribeVersion(version)}'.", exception);
        }
    }

    public static XElement Rewrap(XElement envelope, DataProtectionKek current, Func<string, DataProtectionKek?> keyForVersion, string keyId = "")
    {
        if (!IsWrapped(envelope)) return Wrap(envelope, current, keyId);
        var payload = FindEnvelope(envelope)!;
        var version = (string?)payload.Attribute(VersionAttribute);
        var recordedKeyId = (string?)payload.Attribute("keyId") ?? string.Empty;
        if (recordedKeyId.Length > 0 && recordedKeyId != keyId)
            throw new InvalidOperationException("The wrapped data-protection key id does not match its row.");
        var original = Unwrap(envelope, keyForVersion);
        if (version == current.Version)
        {
            if (recordedKeyId == keyId)
            {
                _ = Unwrap(envelope, keyForVersion, keyId);
                return new XElement(envelope);
            }
            return Wrap(original, current, keyId);
        }
        var rewritten = Wrap(original, current, keyId);
        var verified = Unwrap(rewritten, value => value == current.Version ? current : null, keyId);
        if (!XNode.DeepEquals(original, verified)) throw new InvalidOperationException("The wrapped data-protection descriptor failed its read-back check.");
        return rewritten;
    }

    public static bool IsWrapped(XElement element) => FindEnvelope(element) is not null;

    public static string ReadVersion(XElement element) =>
        (string?)FindEnvelope(element)?.Attribute(VersionAttribute)
        ?? throw new InvalidOperationException("Wrapped descriptor has no KEK version.");

    public static string DescribeVersion(string version) => version.StartsWith("file:", StringComparison.Ordinal)
        ? "file KEK (version identifier redacted)" : version;

    private static InvalidOperationException Unavailable(string version) => version.StartsWith("file:", StringComparison.Ordinal)
        ? new InvalidOperationException("The file KEK is unavailable; restore the matching file key.")
        : new InvalidOperationException($"The KEK version '{DescribeVersion(version)}' required by the data-protection ring is unavailable.");

    public static bool TryReadVersion(XElement element, out string? version)
    {
        version = (string?)FindEnvelope(element)?.Attribute(VersionAttribute);
        return version is not null;
    }

    public static string? OldestReferencedVersion(IEnumerable<string?> keyXml)
    {
        var versions = new List<string>();
        foreach (var xml in keyXml)
        {
            if (string.IsNullOrWhiteSpace(xml)) continue;
            try
            {
                var element = XElement.Parse(xml);
                if (TryReadVersion(element, out var version) && version is not null) versions.Add(version);
            }
            catch (System.Xml.XmlException) { }
        }
        return versions.OrderBy(VersionOrder, StringComparer.Ordinal).FirstOrDefault();
    }

    private static string VersionOrder(string version)
    {
        var at = version.LastIndexOf('@');
        return at > 0 && long.TryParse(version[(at + 1)..], out var number)
            ? version[..at] + "@" + number.ToString("D20", System.Globalization.CultureInfo.InvariantCulture)
            : version;
    }

    private static XElement? FindEnvelope(XElement element) =>
        element.Name == EnvelopeName ? element : element.DescendantsAndSelf(EnvelopeName).FirstOrDefault();

    private static void Validate(DataProtectionKek kek)
    {
        if (string.IsNullOrWhiteSpace(kek.Version)) throw new InvalidOperationException("A KEK version is required.");
        if (kek.Key.Length != 32) throw new InvalidOperationException("The data-protection KEK must contain exactly 256 bits.");
    }
}

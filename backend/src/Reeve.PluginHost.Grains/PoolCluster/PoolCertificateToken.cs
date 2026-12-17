using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolCertificateToken
{
    public const string UriPrefix = "reeve:pool-token:";

    private const string SubjectAlternativeName = "2.5.29.17";

    private static readonly Asn1Tag UniformResourceIdentifier = new(TagClass.ContextSpecific, 6);

    public static string UriOf(string tokenFingerprint) => UriPrefix + tokenFingerprint;

    public static string? Of(X509Certificate2 certificate) =>
        certificate.Extensions[SubjectAlternativeName] is { } extension
            ? UrisOf(extension.RawData)
                .Where(uri => uri.StartsWith(UriPrefix, StringComparison.Ordinal))
                .Select(uri => uri[UriPrefix.Length..])
                .FirstOrDefault()
            : null;

    private static IEnumerable<string> UrisOf(byte[] rawData)
    {
        var names = new AsnReader(rawData, AsnEncodingRules.DER).ReadSequence();
        var uris = new List<string>();
        while (names.HasData)
        {
            var tag = names.PeekTag();
            if (tag == UniformResourceIdentifier)
            {
                uris.Add(names.ReadCharacterString(UniversalTagNumber.IA5String, UniformResourceIdentifier));
            }
            else
            {
                names.ReadEncodedValue();
            }
        }

        return uris;
    }
}

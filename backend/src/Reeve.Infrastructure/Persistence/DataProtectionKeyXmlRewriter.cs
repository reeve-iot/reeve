using System.Xml.Linq;

namespace Reeve.Infrastructure.Persistence;

public sealed record RewrittenDataProtectionKey(string Xml, bool Changed);

public static class DataProtectionKeyXmlRewriter
{
    private static readonly XName EncryptedSecretName = XName.Get("encryptedSecret", "http://schemas.asp.net/2015/03/dataProtection");

    public static RewrittenDataProtectionKey Rewrite(string xml, DataProtectionKek? current, Func<string, DataProtectionKek?> keyForVersion)
    {
        XDocument document;
        try { document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace); }
        catch { return new RewrittenDataProtectionKey(xml, false); }

        var keyElement = document.Root;
        if (keyElement?.Name.LocalName != "key") return new RewrittenDataProtectionKey(xml, false);
        var keyId = (string?)keyElement.Attribute("id") ?? string.Empty;
        var protectedElement = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "masterKey" && element.Attributes().Any(attribute => attribute.Name.LocalName == "requiresEncryption"));
        var wrappedElement = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "encryptedSecret" && DataProtectionKekEnvelope.IsWrapped(element));

        if (protectedElement is null && wrappedElement is null) return new RewrittenDataProtectionKey(xml, false);
        var target = wrappedElement ?? protectedElement!;
        if (current is null)
        {
            if (DataProtectionKekEnvelope.IsWrapped(target))
            {
                var version = DataProtectionKekEnvelope.ReadVersion(target);
                throw new InvalidOperationException($"The wrapped data-protection key requires KEK version '{DataProtectionKekEnvelope.DescribeVersion(version)}', but no readable KEK is configured.");
            }
            return new RewrittenDataProtectionKey(xml, false);
        }

        var rewritten = DataProtectionKekEnvelope.Rewrap(target, current, keyForVersion, keyId);
        if (XNode.DeepEquals(target, rewritten)) return new RewrittenDataProtectionKey(xml, false);

        var verify = DataProtectionKekEnvelope.Unwrap(rewritten, version => version == current.Version ? current : keyForVersion(version), keyId);
        var original = DataProtectionKekEnvelope.IsWrapped(target)
            ? DataProtectionKekEnvelope.Unwrap(target, keyForVersion)
            : target;
        if (!XNode.DeepEquals(original, verify)) throw new InvalidOperationException("The wrapped data-protection key failed its read-back check.");

        var encryptedSecret = new XElement(EncryptedSecretName,
            new XAttribute("decryptorType", DataProtectionKekXmlDecryptor.RecordedTypeName), rewritten);
        target.ReplaceWith(encryptedSecret);
        return new RewrittenDataProtectionKey(document.ToString(SaveOptions.DisableFormatting), true);
    }
}

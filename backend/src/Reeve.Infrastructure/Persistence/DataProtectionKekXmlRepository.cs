using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Reeve.Infrastructure.Persistence;

public sealed class DataProtectionKekXmlRepository(IXmlRepository inner, DataProtectionKekContext context) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var elements = inner.GetAllElements();
        foreach (var element in elements)
        {
            if (element.Name.LocalName != "key") continue;
            var encrypted = element.Descendants().FirstOrDefault(node =>
                node.Name.LocalName == "encryptedSecret" && DataProtectionKekEnvelope.IsWrapped(node));
            if (encrypted is null) continue;
            var rowId = (string?)element.Attribute("id") ?? string.Empty;
            var envelopeId = (string?)encrypted.DescendantsAndSelf()
                .FirstOrDefault(node => node.Name.LocalName == "encryptedDescriptor")?.Attribute("keyId") ?? string.Empty;
            if (rowId.Length == 0 || envelopeId != rowId)
                throw new InvalidOperationException("A wrapped data-protection key does not match its XML repository row.");
        }
        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        if (context.Current is not null)
        {
            var rewritten = DataProtectionKeyXmlRewriter.Rewrite(element.ToString(SaveOptions.DisableFormatting), context.Current, context.Find);
            inner.StoreElement(XElement.Parse(rewritten.Xml), friendlyName);
            return;
        }
        inner.StoreElement(element, friendlyName);
    }
}

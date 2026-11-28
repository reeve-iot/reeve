using System.Xml.Linq;

namespace Reeve.PluginAbstractions.Upnp;

/// <summary>Turns a UPnP GENA <c>NOTIFY</c> body into changed state-variable pairs — the shared, pure piece
/// the DLNA and Sonos drivers would otherwise each re-implement.</summary>
public static class GenaEventParser
{
    private const string EventNamespace = "urn:schemas-upnp-org:event-1-0";

    /// <summary>Matches by LOCAL name, so namespace prefixes are irrelevant; a <c>LastChange</c> value is
    /// un-escaped nested XML for the driver to parse further. Malformed XML yields an empty map.</summary>
    public static IReadOnlyDictionary<string, string> ParsePropertySet(string xml)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return result;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return result;
        }

        foreach (var property in doc.Descendants().Where(el => el.Name.LocalName == "property"))
        {
            foreach (var variable in property.Elements())
            {
                result[variable.Name.LocalName] = variable.Value;
            }
        }

        return result;
    }
}

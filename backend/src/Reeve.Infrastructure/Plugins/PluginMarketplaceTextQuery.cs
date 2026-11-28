using System.Text;

namespace Reeve.Infrastructure.Plugins;

public static class PluginMarketplaceTextQuery
{
    public static string ToPrefixTsQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        var terms = new List<string>();
        var term = new StringBuilder();
        foreach (var ch in query)
        {
            if (char.IsLetterOrDigit(ch))
            {
                term.Append(ch);
                continue;
            }

            if (term.Length > 0)
            {
                terms.Add(term.ToString());
                term.Clear();
            }
        }

        if (term.Length > 0)
        {
            terms.Add(term.ToString());
        }

        return string.Join(" & ", terms.Select(t => t + ":*"));
    }
}

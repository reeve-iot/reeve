using Reeve.Application.Repositories;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Repositories;

public static class RepositoryLocations
{
    public static string OciRegistry(string reference) =>
        OciReference.TryParse($"{reference}:latest", out var oci) ? $"https://{oci.Registry}/" : reference;

    public static string Plugin(PluginRepositoryProvider provider, string slug)
    {
        if (provider == PluginRepositoryProvider.Oci)
            return OciRegistry(slug);
        if (provider != PluginRepositoryProvider.GitLab)
            return $"https://github.com/{slug}";

        var trimmed = slug.Trim().Trim('/');
        var firstSlash = trimmed.IndexOf('/');
        var host = firstSlash > 0 ? trimmed[..firstSlash] : trimmed;
        var path = firstSlash > 0 ? trimmed[(firstSlash + 1)..] : string.Empty;
        return $"https://{host}/{path}";
    }

    public static string Widget(WidgetRepositoryProvider provider, string url) =>
        provider == WidgetRepositoryProvider.Oci ? OciRegistry(url) : url;
}

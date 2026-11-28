using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginAssemblyValidator
{
    public static bool IsManagedAssembly(string path, out string? reason)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                reason = "no_clr_metadata";
                return false;
            }
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
            {
                reason = "not_an_assembly";
                return false;
            }
            reason = null;
            return true;
        }
        catch (BadImageFormatException)
        {
            reason = "not_pe_image";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"unreadable: {ex.Message}";
            return false;
        }
    }
}

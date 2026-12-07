using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Reeve.PluginPackaging;

public static class PluginTargetFrameworkReader
{
    public static Version? Read(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return null;
            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (!string.Equals(GetAttributeTypeName(metadata, attribute.Constructor),
                        "System.Runtime.Versioning.TargetFrameworkAttribute", StringComparison.Ordinal))
                    continue;
                var blob = metadata.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1)
                    return null;
                var framework = blob.ReadSerializedString();
                if (framework is null || !framework.StartsWith(".NETCoreApp,Version=v", StringComparison.Ordinal))
                    return null;
                return Version.TryParse(framework[".NETCoreApp,Version=v".Length..], out var version)
                    ? version
                    : null;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    private static string? GetAttributeTypeName(MetadataReader metadata, EntityHandle constructor)
    {
        EntityHandle type = constructor.Kind switch
        {
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default,
        };
        return type.Kind switch
        {
            HandleKind.TypeReference => FullName(metadata, metadata.GetTypeReference((TypeReferenceHandle)type).Namespace,
                metadata.GetTypeReference((TypeReferenceHandle)type).Name),
            HandleKind.TypeDefinition => FullName(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)type).Namespace,
                metadata.GetTypeDefinition((TypeDefinitionHandle)type).Name),
            _ => null,
        };
    }

    private static string FullName(MetadataReader metadata, StringHandle ns, StringHandle name) =>
        $"{metadata.GetString(ns)}.{metadata.GetString(name)}";
}

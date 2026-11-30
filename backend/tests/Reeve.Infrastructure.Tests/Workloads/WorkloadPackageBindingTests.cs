using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadPackageBindingTests
{
    public static TheoryData<string> WorkloadAssemblies() => new()
    {
        "Reeve.Workloads.Abstractions",
        "Reeve.Workloads.Core",
        "Reeve.Workloads.Domain",
        "Reeve.Workloads.Manifest",
        "Reeve.Workloads.EntityFrameworkCore",
        "Reeve.Workloads.EntityFrameworkCore.PostgreSql",
        "Reeve.Workloads.Providers.Docker",
        "Reeve.Workloads.Providers.Kubernetes",
        "Reeve.Workloads.Providers.Manual",
    };

    [Theory]
    [MemberData(nameof(WorkloadAssemblies))]
    public void Every_referenced_type_and_member_binds_against_the_shipped_dependencies(string assemblyName)
    {
        var assembly = Assembly.Load(assemblyName);
        var module = assembly.ManifestModule;

        using var pe = new PEReader(File.OpenRead(assembly.Location));
        var metadata = pe.GetMetadataReader();
        var unresolved = new List<string>();

        foreach (var handle in metadata.TypeReferences)
        {
            var token = MetadataTokens.GetToken(handle);
            Bind(() => module.ResolveType(token), () => DescribeType(metadata, handle), unresolved);
        }

        foreach (var handle in metadata.MemberReferences)
        {
            var token = MetadataTokens.GetToken(handle);
            Bind(() => module.ResolveMember(token), () => DescribeMember(metadata, handle), unresolved);
        }

        unresolved.Should().BeEmpty(
            "{0} was compiled against dependency versions this build no longer ships; align the version in "
            + "Directory.Packages.props with the one the Reeve.Workloads package depends on", assemblyName);
    }

    private static void Bind(Action resolve, Func<string> describe, List<string> unresolved)
    {
        try
        {
            resolve();
        }
        catch (Exception ex) when (ex is MissingMemberException or TypeLoadException or FileNotFoundException
                                       or FileLoadException or BadImageFormatException)
        {
            unresolved.Add($"{describe()}: {ex.GetType().Name}: {ex.Message}");
        }
        catch (ArgumentException)
        {
        }
    }

    private static string DescribeType(MetadataReader metadata, TypeReferenceHandle handle)
    {
        var type = metadata.GetTypeReference(handle);
        var ns = metadata.GetString(type.Namespace);
        var name = metadata.GetString(type.Name);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    private static string DescribeMember(MetadataReader metadata, MemberReferenceHandle handle)
    {
        var member = metadata.GetMemberReference(handle);
        var name = metadata.GetString(member.Name);
        return member.Parent.Kind == HandleKind.TypeReference
            ? $"{DescribeType(metadata, (TypeReferenceHandle)member.Parent)}.{name}"
            : name;
    }
}

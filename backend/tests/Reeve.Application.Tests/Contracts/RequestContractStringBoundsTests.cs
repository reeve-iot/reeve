using System.ComponentModel.DataAnnotations;
using System.Reflection;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Validation;
using Reeve.Contracts.Workloads;

namespace Reeve.Application.Tests.Contracts;

public sealed class RequestContractStringBoundsTests
{
    private const string AllowlistFile = "request-contract-unbounded-strings.txt";

    [Fact]
    public void Request_contract_strings_are_bounded_or_explicitly_unbounded()
    {
        var offenders = ContractStringOffenders().ToHashSet(StringComparer.Ordinal);
        var allowlist = ReadAllowlist();

        var unlisted = offenders.Except(allowlist).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var listedButBounded = allowlist.Except(offenders).OrderBy(x => x, StringComparer.Ordinal).ToList();

        unlisted.Should().BeEmpty(
            "every string on a *Request/*Command contract is length-bounded ([MaxLength]/[StringLength]) " +
            $"or marked [UnboundedText(\"reason\")], or listed in {AllowlistFile}. Unlisted offenders: {string.Join(", ", unlisted)}");

        listedButBounded.Should().BeEmpty(
            $"these strings are bounded now, so remove them from {AllowlistFile}: " +
            string.Join(", ", listedButBounded));
    }

    [Fact]
    public void Unbounded_string_scan_walks_nested_dtos()
    {
        var offenders = ContractStringOffenders().ToHashSet(StringComparer.Ordinal);

        offenders.Should().Contain(
            "SceneExportDto.Name",
            "SceneExportDto is reachable only via the BundleImportRequest.Scenes dictionary VALUE type, so " +
            "surfacing its unbounded string proves the scan walks dictionary value types");
        offenders.Should().Contain("SceneExportDto.Icon");
        offenders.Should().Contain("SceneExportDto.Color");
    }

    [Fact]
    public void Unbounded_string_scan_walks_collection_elements()
    {
        var offenders = ContractStringOffenders().ToHashSet(StringComparer.Ordinal);

        offenders.Should().Contain(
            "SceneExportDeviceActionDto.TargetValueJson",
            "SceneExportDeviceActionDto is reachable only as the ELEMENT type of the " +
            "SceneExportDto.Actions collection, so surfacing its unbounded string proves the scan walks " +
            "collection element types");
        offenders.Should().Contain("SceneExportDeviceActionDto.CapabilityKey");
    }

    [Fact]
    public void Offender_detector_is_not_a_rubber_stamp()
    {
        RequestContractTypes().Should().HaveCountGreaterThan(50);

        RequestContractTypes().Select(t => t.Assembly.GetName().Name).Distinct().Should().Contain(
            ["Reeve.Contracts", "Reeve.Api.Contracts", "Reeve.Workloads.Abstractions", "ReeveWorkflow.Abstractions"],
            "every assembly that declares request contracts is scanned");

        IsUnboundedString(typeof(BoundedProbe).GetProperty(nameof(BoundedProbe.Bounded))!).Should().BeFalse();
        IsUnboundedString(typeof(ParamBoundedProbe).GetProperty(nameof(ParamBoundedProbe.Bounded))!).Should().BeFalse();
        IsUnboundedString(typeof(UnboundedProbe).GetProperty(nameof(UnboundedProbe.Loose))!).Should().BeTrue();
        IsUnboundedString(typeof(MarkedProbe).GetProperty(nameof(MarkedProbe.Marked))!).Should().BeFalse();

        IsUnboundedString(typeof(CreateSceneRequest).GetProperty(nameof(CreateSceneRequest.Name))!).Should().BeFalse();
    }

    private sealed record BoundedProbe([property: MaxLength(10)] string Bounded);

    private sealed record ParamBoundedProbe([MaxLength(10)] string Bounded);

    private sealed record UnboundedProbe(string Loose);

    private sealed record MarkedProbe([property: UnboundedText("test probe")] string Marked);

    private static IEnumerable<string> ContractStringOffenders()
    {
        var offenders = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<Type>();
        var queue = new Queue<Type>(RequestContractTypes());

        while (queue.Count > 0)
        {
            var type = queue.Dequeue();
            if (!visited.Add(type))
            {
                continue;
            }

            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.PropertyType == typeof(string))
                {
                    if (IsUnboundedString(p))
                    {
                        offenders.Add($"{type.Name}.{p.Name}");
                    }

                    continue;
                }

                foreach (var nested in NestedContractTypes(p.PropertyType))
                {
                    if (!visited.Contains(nested))
                    {
                        queue.Enqueue(nested);
                    }
                }
            }
        }

        return offenders;
    }

    private static IEnumerable<Type> NestedContractTypes(Type propertyType)
    {
        if (propertyType.IsArray)
        {
            var elementType = propertyType.GetElementType();
            if (elementType is not null && IsContractType(elementType))
            {
                yield return elementType;
            }
        }

        foreach (var iface in new[] { propertyType }.Concat(propertyType.GetInterfaces()))
        {
            if (!iface.IsGenericType)
            {
                continue;
            }

            var definition = iface.GetGenericTypeDefinition();
            if (definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(IDictionary<,>))
            {
                var valueType = iface.GetGenericArguments()[1];
                if (IsContractType(valueType))
                {
                    yield return valueType;
                }
            }
            else if (definition == typeof(IReadOnlyCollection<>)
                     || definition == typeof(IReadOnlyList<>)
                     || definition == typeof(IEnumerable<>)
                     || definition == typeof(ICollection<>)
                     || definition == typeof(IList<>)
                     || definition == typeof(List<>))
            {
                var elementType = iface.GetGenericArguments()[0];
                if (IsContractType(elementType))
                {
                    yield return elementType;
                }
            }
        }

        if (IsContractType(propertyType))
        {
            yield return propertyType;
        }
    }

    private static bool IsContractType(Type t)
        => t.IsClass
           && !t.IsAbstract
           && ContractAssemblies.IsContractNamespace(t.Namespace);

    private static IEnumerable<Type> RequestContractTypes()
        => ContractAssemblies.PublicContractTypes()
            .Where(t => t.Name.EndsWith("Request", StringComparison.Ordinal)
                        || t.Name.EndsWith("Command", StringComparison.Ordinal));

    private static bool IsUnboundedString(PropertyInfo p)
    {
        if (p.PropertyType != typeof(string) || HasBound(p))
        {
            return false;
        }

        var ctorParam = p.DeclaringType?
            .GetConstructors()
            .SelectMany(c => c.GetParameters())
            .FirstOrDefault(pp => pp.ParameterType == typeof(string)
                                  && string.Equals(pp.Name, p.Name, StringComparison.Ordinal));

        return ctorParam is null || !HasBound(ctorParam);
    }

    private static bool HasBound(PropertyInfo p)
        => p.GetCustomAttribute<MaxLengthAttribute>() is not null
           || p.GetCustomAttribute<StringLengthAttribute>() is not null
           || p.GetCustomAttribute<UnboundedTextAttribute>() is not null;

    private static bool HasBound(ParameterInfo p)
        => p.GetCustomAttribute<MaxLengthAttribute>() is not null
           || p.GetCustomAttribute<StringLengthAttribute>() is not null
           || p.GetCustomAttribute<UnboundedTextAttribute>() is not null;

    private static HashSet<string> ReadAllowlist()
    {
        var path = Path.Combine(AppContext.BaseDirectory, AllowlistFile);
        File.Exists(path).Should().BeTrue($"the list {AllowlistFile} must be copied next to the test assembly");
        return File.ReadAllLines(path)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);
    }
}

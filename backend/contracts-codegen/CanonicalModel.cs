using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.ContractsCodegen;

internal static class CanonicalModel
{
    private static readonly Type CanonicalDeviceBase = typeof(CanonicalDevice);

    public static IReadOnlyList<DeviceCatalog> BuildCatalog()
    {
        var result = new List<DeviceCatalog>();
        foreach (DeviceType deviceType in Enum.GetValues<DeviceType>())
        {
            if (deviceType == DeviceType.Unknown)
            {
                continue;
            }

            var recordType = ResolveRecordType(deviceType);
            var descriptors = new List<CanonicalCapabilityDescriptor>();
            foreach (var member in EnumerateCapabilityMembers(recordType))
            {
                descriptors.AddRange(MapMember(deviceType, member, parentKey: TypeKey(deviceType))
                    .Select(descriptor => WithCommand(descriptor, deviceType, recordType, member, TypeKey(deviceType))));
            }

            result.Add(new DeviceCatalog(deviceType, recordType, descriptors));
        }

        return result;
    }

    private static Type ResolveRecordType(DeviceType deviceType)
    {
        var typeName = $"{deviceType}Device";
        var type = CanonicalDeviceBase.Assembly.GetType($"{CanonicalDeviceBase.Namespace}.{typeName}")
            ?? throw new InvalidOperationException($"No canonical record '{typeName}' for DeviceType.{deviceType}.");
        return type;
    }

    public static IReadOnlyList<PropertyInfo> EnumerateCapabilityMembers(Type recordType)
    {
        var members = new List<PropertyInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var param in PrimaryConstructorParameters(recordType))
        {
            var prop = recordType.GetProperty(param.Name!, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null)
            {
                continue;
            }

            if (prop.DeclaringType == CanonicalDeviceBase)
            {
                continue;
            }

            seen.Add(prop.Name);
            members.Add(prop);
        }

        foreach (var prop in recordType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                     .Where(p => !seen.Contains(p.Name) && IsInitOnly(p))
                     .OrderBy(p => p.MetadataToken))
        {
            members.Add(prop);
        }

        return members;
    }

    private static bool IsInitOnly(PropertyInfo property) =>
        property.SetMethod is { } setter
        && setter.ReturnParameter.GetRequiredCustomModifiers()
            .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit));

    public static IReadOnlyList<ParameterInfo> PrimaryConstructorParameters(Type recordType)
    {
        var ctor = recordType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        return ctor.GetParameters();
    }

    private static IEnumerable<CanonicalCapabilityDescriptor> MapMember(
        DeviceType deviceType, PropertyInfo member, string parentKey)
    {
        var key = $"{parentKey}.{CamelCase(member.Name)}";
        var label = Humanize(member.Name);
        var underlying = Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType;

        if (MapScalar(deviceType, member, parentKey, key, label, underlying) is { } scalar)
        {
            yield return scalar;
            yield break;
        }

        if (IsCompositeRecord(underlying))
        {
            foreach (var leaf in MapComposite(key, underlying))
            {
                yield return leaf;
            }

            yield break;
        }

        throw new InvalidOperationException(
            $"Unmapped capability member {deviceType}.{member.Name} of type {member.PropertyType}.");
    }

    private static CanonicalCapabilityDescriptor? MapScalar(
        DeviceType deviceType, PropertyInfo member, string parentKey, string key, string label, Type underlying)
    {
        if (IsChannelList(underlying))
        {
            return new CanonicalCapabilityDescriptor($"{parentKey}.channels", CapabilityKind.Channel, label);
        }

        if (GetAttribute<CanonicalTokenSetAttribute>(member) is not null)
        {
            if (!IsStringList(underlying))
            {
                throw new InvalidOperationException(
                    $"{deviceType}.{member.Name} carries [CanonicalTokenSet] but is {member.PropertyType}; " +
                    "a TokenSet member must be an IReadOnlyList<string>.");
            }

            return new CanonicalCapabilityDescriptor(key, CapabilityKind.TokenSet, label) { Role = RoleOf(member) };
        }

        if (underlying == typeof(ColorValue))
        {
            return new CanonicalCapabilityDescriptor(key, CapabilityKind.Color, label) { Role = RoleOf(member) };
        }

        if (underlying == typeof(bool))
        {
            return new CanonicalCapabilityDescriptor(key, CapabilityKind.Toggle, label) { Role = RoleOf(member) };
        }

        if (underlying == typeof(string))
        {
            return MapString(member, key, label);
        }

        return IsNumeric(underlying) ? MapNumber(key, label, member) : null;
    }

    private static CanonicalCapabilityDescriptor MapString(PropertyInfo member, string key, string label)
    {
        if (TryGetEnumTokens(member, out var tokens))
        {
            return new CanonicalCapabilityDescriptor(
                key, CapabilityKind.Enum, label, AllowedTokens: tokens) { Role = RoleOf(member) };
        }

        var kind = GetAttribute<CanonicalOpenEnumAttribute>(member) is not null ? CapabilityKind.OpenEnum : CapabilityKind.Text;
        return new CanonicalCapabilityDescriptor(key, kind, label) { Role = RoleOf(member) };
    }

    private static IEnumerable<CanonicalCapabilityDescriptor> MapComposite(string key, Type composite)
    {
        foreach (var leaf in EnumerateCapabilityMembers(composite))
        {
            var leafUnderlying = Nullable.GetUnderlyingType(leaf.PropertyType) ?? leaf.PropertyType;
            if (!IsNumeric(leafUnderlying))
            {
                throw new InvalidOperationException(
                    $"Composite '{composite.Name}.{leaf.Name}' is not numeric; one-level recursion only supports numeric leaves.");
            }

            if (GetAttribute<CanonicalCommandAttribute>(leaf) is not null)
            {
                throw new InvalidOperationException(
                    $"Composite leaf '{composite.Name}.{leaf.Name}' carries [CanonicalCommand]; only a top-level member can be a command.");
            }

            yield return MapNumber($"{key}.{CamelCase(leaf.Name)}", Humanize(leaf.Name), leaf);
        }
    }

    private static CanonicalCapabilityDescriptor MapNumber(string key, string label, PropertyInfo member)
    {
        string? unit = GetAttribute<CanonicalUnitAttribute>(member)?.Unit;
        double? min = null;
        double? max = null;
        if (GetAttribute<RangeAttribute>(member) is { } range)
        {
            min = ToDouble(range.Minimum);
            max = ToDouble(range.Maximum);
        }

        double? step = GetAttribute<CanonicalStepAttribute>(member)?.Step;
        return new CanonicalCapabilityDescriptor(key, CapabilityKind.Number, label, unit, min, max, step) { Role = RoleOf(member) };
    }

    private static bool IsNumeric(Type t) =>
        t == typeof(int) || t == typeof(long) || t == typeof(double) ||
        t == typeof(float) || t == typeof(short) || t == typeof(decimal);

    private static bool IsChannelList(Type t)
    {
        if (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(IReadOnlyList<>))
        {
            return false;
        }

        var element = t.GetGenericArguments()[0];
        return IsCanonicalRecord(element) && element.Name.EndsWith("Channel", StringComparison.Ordinal);
    }

    private static bool IsStringList(Type t) =>
        t.IsGenericType &&
        t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) &&
        t.GetGenericArguments()[0] == typeof(string);

    private static bool IsCompositeRecord(Type t) =>
        IsCanonicalRecord(t) && t != typeof(ColorValue) && !t.Name.EndsWith("Channel", StringComparison.Ordinal);

    private static bool IsCanonicalRecord(Type t) =>
        t.IsClass && t.Namespace == CanonicalDeviceBase.Namespace && t != typeof(string);

    private static bool TryGetEnumTokens(PropertyInfo member, out IReadOnlyList<string> tokens)
    {
        tokens = Array.Empty<string>();
        var attr = GetAttribute<CanonicalEnumAttribute>(member);
        if (attr is null)
        {
            return false;
        }

        tokens = ReadAllTokens(attr.TokensType);
        return true;
    }

    public static IReadOnlyList<string> ReadAllTokens(Type tokensType)
    {
        var all = tokensType.GetProperty("All", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException($"Token class {tokensType.Name} has no public static 'All'.");
        if (all.GetValue(null) is not IEnumerable values)
        {
            throw new InvalidOperationException($"{tokensType.Name}.All did not yield a sequence.");
        }

        var list = new List<string>();
        foreach (var v in values)
        {
            list.Add((string)v!);
        }

        return list;
    }

    private static CapabilityRole? RoleOf(PropertyInfo member) => GetAttribute<CanonicalRoleAttribute>(member)?.Role;

    private static CanonicalCapabilityDescriptor WithCommand(
        CanonicalCapabilityDescriptor descriptor, DeviceType deviceType, Type recordType, PropertyInfo member, string parentKey)
    {
        if (GetAttribute<CanonicalCommandAttribute>(member) is not { } command)
        {
            return descriptor;
        }

        var unknown = command.RestingTokens.Where(t => descriptor.AllowedTokens?.Contains(t) != true).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"{deviceType}.{member.Name} names resting tokens it does not allow: {string.Join(", ", unknown)}.");
        }

        string? supersededBy = null;
        if (command.SupersededBy is { } sibling)
        {
            if (!EnumerateCapabilityMembers(recordType).Any(m => m.Name == sibling))
            {
                throw new InvalidOperationException($"{deviceType}.{member.Name} is superseded by unknown member {sibling}.");
            }

            supersededBy = $"{parentKey}.{CamelCase(sibling)}";
        }

        return descriptor with
        {
            IsCommand = true,
            RestingTokens = command.RestingTokens.Length > 0 ? command.RestingTokens : null,
            SupersededBy = supersededBy,
        };
    }

    private static TAttr? GetAttribute<TAttr>(PropertyInfo member) where TAttr : Attribute =>
        member.GetCustomAttribute<TAttr>(inherit: false);

    private static double ToDouble(object value) =>
        Convert.ToDouble(value, CultureInfo.InvariantCulture);

    public static string TypeKey(DeviceType deviceType) => deviceType.ToString().ToLowerInvariant();

    public static string CamelCase(string pascal)
    {
        if (string.IsNullOrEmpty(pascal))
        {
            return pascal;
        }

        return char.ToLowerInvariant(pascal[0]) + pascal[1..];
    }

    public static string Humanize(string pascal)
    {
        if (string.IsNullOrEmpty(pascal))
        {
            return pascal;
        }

        var sb = new System.Text.StringBuilder(pascal.Length + 4);
        for (int i = 0; i < pascal.Length; i++)
        {
            var c = pascal[i];
            if (i > 0 && char.IsUpper(c))
            {
                sb.Append(' ');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(i == 0 ? char.ToUpperInvariant(c) : c);
            }
        }

        return sb.ToString();
    }
}

internal sealed record DeviceCatalog(
    DeviceType DeviceType,
    Type RecordType,
    IReadOnlyList<CanonicalCapabilityDescriptor> Descriptors);

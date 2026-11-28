using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Domain.Authorization;

public sealed record PatScope(
    [property: JsonPropertyName("permissions")] PatPermissionFilter Permissions,
    [property: JsonPropertyName("devices")] PatDeviceFilter Devices)
{
    public static PatScope FullAccess { get; } = new(
        PatPermissionFilter.Wildcard,
        new PatDeviceFilter { Mode = PatDeviceFilterMode.All });
}

public sealed record PatPermissionFilter
{
    [JsonIgnore]
    public bool IsWildcard { get; init; }

    [JsonIgnore]
    public IReadOnlyList<string> Codes { get; init; } = Array.Empty<string>();

    public static readonly PatPermissionFilter Wildcard = new() { IsWildcard = true };

    public static PatPermissionFilter Explicit(IEnumerable<string> codes) =>
        new() { IsWildcard = false, Codes = codes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };

    public IReadOnlyCollection<string> Intersect(IEnumerable<string> userPermissions)
    {
        var userSet = new HashSet<string>(userPermissions, StringComparer.OrdinalIgnoreCase);
        if (IsWildcard)
        {
            return userSet;
        }

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in Codes)
        {
            if (userSet.Contains(code))
            {
                result.Add(code);
            }
        }
        return result;
    }
}

public enum PatDeviceFilterMode
{
    All = 0,
    Groups = 1,
    Devices = 2,
}

public sealed class PatDeviceFilter
{
    [JsonPropertyName("mode")]
    public PatDeviceFilterMode Mode { get; init; } = PatDeviceFilterMode.All;

    [JsonPropertyName("groupIds")]
    public IReadOnlyList<Guid>? GroupIds { get; init; }

    [JsonPropertyName("deviceIds")]
    public IReadOnlyList<Guid>? DeviceIds { get; init; }
}

public static class PatScopeJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string Serialize(PatScope scope)
    {
        var dto = ToDto(scope);
        return JsonSerializer.Serialize(dto, Options);
    }

    public static PatScope? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var dto = JsonSerializer.Deserialize<PatScopeDto>(json, Options)
            ?? throw new JsonException("PatScope payload deserialised to null.");

        return FromDto(dto);
    }

    internal static PatScopeDto ToDto(PatScope scope)
    {
        var perms = scope.Permissions.IsWildcard
            ? new List<string> { "*" }
            : scope.Permissions.Codes.ToList();
        var devices = scope.Devices.Mode switch
        {
            PatDeviceFilterMode.All => new PatDeviceFilterDto("all", null, null),
            PatDeviceFilterMode.Groups => new PatDeviceFilterDto("groups", scope.Devices.GroupIds?.ToList(), null),
            PatDeviceFilterMode.Devices => new PatDeviceFilterDto("devices", null, scope.Devices.DeviceIds?.ToList()),
            _ => throw new JsonException($"Unknown device filter mode: {scope.Devices.Mode}.")
        };
        return new PatScopeDto(perms, devices);
    }

    internal static PatScope FromDto(PatScopeDto dto)
    {
        if (dto.Permissions is null)
        {
            throw new JsonException("PatScope.permissions is required.");
        }

        var perms = dto.Permissions.Count == 1 && dto.Permissions[0] == "*"
            ? PatPermissionFilter.Wildcard
            : PatPermissionFilter.Explicit(dto.Permissions);

        if (dto.Devices is null)
        {
            throw new JsonException("PatScope.devices is required.");
        }

        var devices = (dto.Devices.Mode ?? string.Empty).ToLowerInvariant() switch
        {
            "all" => new PatDeviceFilter { Mode = PatDeviceFilterMode.All },
            "groups" => new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = dto.Devices.GroupIds ?? new List<Guid>() },
            "devices" => new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = dto.Devices.DeviceIds ?? new List<Guid>() },
            _ => throw new JsonException($"Unknown device filter mode: '{dto.Devices.Mode}'.")
        };

        return new PatScope(perms, devices);
    }
}

internal sealed record PatScopeDto(
    [property: JsonPropertyName("permissions")] IReadOnlyList<string> Permissions,
    [property: JsonPropertyName("devices")] PatDeviceFilterDto Devices);

internal sealed record PatDeviceFilterDto(
    [property: JsonPropertyName("mode")] string? Mode,
    [property: JsonPropertyName("groupIds")] IReadOnlyList<Guid>? GroupIds,
    [property: JsonPropertyName("deviceIds")] IReadOnlyList<Guid>? DeviceIds);

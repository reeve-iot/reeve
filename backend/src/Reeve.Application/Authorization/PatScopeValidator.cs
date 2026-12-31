using System.Text.Json;
using Reeve.Domain.Authorization;
using Reeve.Domain.Permissions;

namespace Reeve.Application.Authorization;

public interface IPatScopeValidator
{
    Task<PatScopeValidationResult> ValidateAsync(
        PatScope candidate,
        IReadOnlyCollection<string> userPermissions,
        CancellationToken cancellationToken = default);
}

public sealed record PatScopeValidationError(string Property, string Message);

public sealed record PatScopeValidationResult(
    IReadOnlyList<PatScopeValidationError> Errors,
    IReadOnlyList<string> Warnings)
{
    public bool IsValid => Errors.Count == 0;
    public static PatScopeValidationResult Empty { get; } =
        new(Array.Empty<PatScopeValidationError>(), Array.Empty<string>());
}

public sealed class PatScopeValidator(IPatScopeDeviceLookup deviceLookup) : IPatScopeValidator
{
    private static readonly HashSet<string> AuthoringPermissions = new(
        [PermissionCodes.AutomationsManage, PermissionCodes.HelpersManage, PermissionCodes.BlueprintsInstall],
        StringComparer.OrdinalIgnoreCase);

    private readonly IPatScopeDeviceLookup deviceLookup = deviceLookup;

    public async Task<PatScopeValidationResult> ValidateAsync(
        PatScope candidate,
        IReadOnlyCollection<string> userPermissions,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<PatScopeValidationError>();
        var warnings = new List<string>();

        ValidatePermissions(candidate, userPermissions, errors, warnings);
        await ValidateDevicesAsync(candidate, errors, cancellationToken);
        WarnAboutAuthoring(candidate, warnings);

        return new PatScopeValidationResult(errors, warnings);
    }

    private static void WarnAboutAuthoring(PatScope candidate, List<string> warnings)
    {
        if (candidate.Devices.Mode != PatDeviceFilterMode.All
            && !HoldsMoreCodesThanExist(candidate.Permissions)
            && (candidate.Permissions.IsWildcard
                || candidate.Permissions.Codes.Any(code => AuthoringPermissions.Contains(code))))
        {
            warnings.Add(
                "A token limited to some devices cannot create, change, switch on or debug automations, " +
                "workflows or helpers, or install blueprints; it can still run automations.");
        }
    }

    private static bool HoldsMoreCodesThanExist(PatPermissionFilter permissions) =>
        !permissions.IsWildcard && permissions.Codes.Count > PermissionCodes.All.Count;

    private static void ValidatePermissions(
        PatScope candidate,
        IReadOnlyCollection<string> userPermissions,
        List<PatScopeValidationError> errors,
        List<string> warnings)
    {
        if (HoldsMoreCodesThanExist(candidate.Permissions))
        {
            errors.Add(new PatScopeValidationError(
                "scopes.permissions",
                $"A token scope lists at most {PermissionCodes.All.Count} permission codes, one of each that exists."));
            return;
        }

        if (!candidate.Permissions.IsWildcard)
        {
            var userSet = new HashSet<string>(userPermissions, StringComparer.OrdinalIgnoreCase);
            var knownCodes = new HashSet<string>(PermissionCodes.All, StringComparer.OrdinalIgnoreCase);

            foreach (var (i, code) in candidate.Permissions.Codes.Index())
            {
                if (string.IsNullOrWhiteSpace(code))
                {
                    errors.Add(new PatScopeValidationError(
                        $"scopes.permissions[{i}]",
                        "Permission code must not be blank."));
                    continue;
                }

                if (!knownCodes.Contains(code))
                {
                    errors.Add(new PatScopeValidationError(
                        $"scopes.permissions[{i}]",
                        $"Unknown permission code '{code}'."));
                    continue;
                }

                if (!PatCapabilityCeiling.Allowed.Contains(code))
                {
                    errors.Add(new PatScopeValidationError(
                        $"scopes.permissions[{i}]",
                        $"Permission '{code}' is not available to personal access tokens. Tokens are " +
                        "capped at the automation surface (reading the home, controlling devices, " +
                        "sending notifications); administrative work needs an interactive session."));
                    continue;
                }

                if (!userSet.Contains(code))
                {
                    warnings.Add(
                        $"Permission '{code}' is not currently granted to the issuing user " +
                        "and will be silently dropped at request time.");
                }
            }
        }
    }

    private async Task ValidateDevicesAsync(
        PatScope candidate,
        List<PatScopeValidationError> errors,
        CancellationToken cancellationToken)
    {
        switch (candidate.Devices.Mode)
        {
            case PatDeviceFilterMode.All:
                break;

            case PatDeviceFilterMode.Groups:
                if (candidate.Devices.GroupIds is null || candidate.Devices.GroupIds.Count == 0)
                {
                    errors.Add(new PatScopeValidationError(
                        "scopes.devices.groupIds",
                        "At least one group id is required when mode = 'groups'."));
                    break;
                }
                var unknownGroups = await deviceLookup.FindMissingGroupIdsAsync(candidate.Devices.GroupIds, cancellationToken);
                foreach (var groupId in unknownGroups)
                {
                    errors.Add(new PatScopeValidationError(
                        "scopes.devices.groupIds",
                        $"Unknown group id '{groupId}'."));
                }
                break;

            case PatDeviceFilterMode.Devices:
                if (candidate.Devices.DeviceIds is null || candidate.Devices.DeviceIds.Count == 0)
                {
                    errors.Add(new PatScopeValidationError(
                        "scopes.devices.deviceIds",
                        "At least one device id is required when mode = 'devices'."));
                    break;
                }
                var unknownDevices = await deviceLookup.FindMissingDeviceIdsAsync(candidate.Devices.DeviceIds, cancellationToken);
                foreach (var deviceId in unknownDevices)
                {
                    errors.Add(new PatScopeValidationError(
                        "scopes.devices.deviceIds",
                        $"Unknown device id '{deviceId}'."));
                }
                break;

            default:
                errors.Add(new PatScopeValidationError(
                    "scopes.devices.mode",
                    $"Unsupported device filter mode '{candidate.Devices.Mode}'."));
                break;
        }
    }
}

public interface IPatScopeDeviceLookup
{
    Task<IReadOnlyCollection<Guid>> FindMissingDeviceIdsAsync(
        IReadOnlyCollection<Guid> candidateIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<Guid>> FindMissingGroupIdsAsync(
        IReadOnlyCollection<Guid> candidateIds,
        CancellationToken cancellationToken = default);
}

public static class PatScopeParser
{
    public static PatScope? Parse(string? json, List<PatScopeValidationError> errors)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return PatScopeJson.TryParse(json);
        }
        catch (JsonException ex)
        {
            errors.Add(new PatScopeValidationError("scopes", $"Malformed scope JSON: {ex.Message}"));
            return null;
        }
    }
}

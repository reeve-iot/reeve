using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Controllers;

/// <summary>CRUD + write surface for helpers. Reading needs <see cref="PermissionCodes.DashboardsView"/>, changing a
/// value <see cref="PermissionCodes.DevicesControl"/>, and every other call <see cref="PermissionCodes.HelpersManage"/>,
/// which also grants the first two. Without helper management, a helper attached to a device follows the caller's access
/// to that device: hidden when it cannot view it, read-only when it cannot control it. An unrecognised type is rejected
/// with 400.</summary>
[ApiController]
[Route("api/helpers")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class HelpersController(
    IHelperService helperService,
    Reeve.Application.Helpers.IHelperExpressionPreviewService expressionPreviewService,
    IAuthorizationService authorizationService,
    DeviceAccessContextProvider accessContexts,
    ISystemClock systemClock) : ReeveControllerBase
{
    private const string HelperNotFoundMessage = "Helper not found";
    private const string HelperInvalidValueKey = "helper_invalid_value";

    private enum DeviceReach
    {
        Hidden,
        ReadOnly,
        Control,
    }

    private readonly IHelperService helperService = helperService;
    private readonly Reeve.Application.Helpers.IHelperExpressionPreviewService expressionPreviewService =
        expressionPreviewService;

    /// <summary>Evaluates a candidate against the worker's own context, so preview and saved value cannot
    /// disagree. The generic <c>/api/expressions/preview</c> has no device state and answers null. An expression that does not
    /// parse, and a name that fits no device or several, answer 200 with <c>ok</c> false and the reason.</summary>
    [HttpPost("preview-expression")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.HelpersManage)]
    [ProducesResponseType<PreviewHelperExpressionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<HelperErrorResponse>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PreviewHelperExpressionResponse>> PreviewExpression(
        [FromBody] PreviewHelperExpressionRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return BadRequest(new HelperErrorResponse("bad_request", "Request body is required."));

        var (body, form, refused) = await StoredFormAsync(
            request.ExpressionBody,
            alreadyStored: null,
            unnamed => Ok(new PreviewHelperExpressionResponse(
                false, null, null, new PreviewHelperExpressionError(MessageOf(unnamed), unnamed.Position, null))),
            cancellationToken);
        if (refused is not null)
            return refused;

        var result = await expressionPreviewService.PreviewAsync(body ?? string.Empty, cancellationToken);
        return Ok(new PreviewHelperExpressionResponse(
            result.Ok,
            result.Value,
            result.Type,
            result.Error is null
                ? null
                : new PreviewHelperExpressionError(
                    result.Error.Message,
                    result.Error.Position is { } position ? form?.TypedPosition(position) ?? position : null,
                    result.Error.Suggestion)));
    }

    /// <summary>List helpers, optionally filtered by attached logical device.</summary>
    [HttpGet]
    [Authorize(Policy = ReeveAuthorizationPolicies.HelpersRead)]
    [ProducesResponseType<IReadOnlyCollection<HelperDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<HelperDto>>> List(
        [FromQuery] Guid? deviceId,
        CancellationToken cancellationToken)
    {
        if (deviceId.HasValue && await ReachOfAsync(deviceId, cancellationToken) == DeviceReach.Hidden)
        {
            return Ok(Array.Empty<HelperDto>());
        }

        return Ok(await VisibleAsync(await helperService.ListAsync(deviceId, cancellationToken), cancellationToken));
    }

    /// <summary>List the helpers that stop updating when this device is renamed. Stored expressions hold ids, so none do.
    /// Empty too for a device the caller cannot view, unless the caller may manage helpers.</summary>
    [HttpGet("reading-device/{deviceId:guid}")]
    [Authorize(Policy = ReeveAuthorizationPolicies.HelpersRead)]
    [ProducesResponseType<IReadOnlyCollection<HelperDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<HelperDto>>> ListReadingDevice(
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        if (await ReachOfAsync(deviceId, cancellationToken) == DeviceReach.Hidden)
        {
            return Ok(Array.Empty<HelperDto>());
        }

        return Ok(await VisibleAsync(await helperService.ListReadingDeviceAsync(deviceId, cancellationToken), cancellationToken));
    }

    /// <summary>Get a single helper by id.</summary>
    [HttpGet("{id:guid}")]
    [Authorize(Policy = ReeveAuthorizationPolicies.HelpersRead)]
    [ProducesResponseType<HelperDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HelperDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        var helper = await helperService.GetAsync(id, cancellationToken);
        if (helper == null || await ReachOfAsync(helper.AttachedToLogicalDeviceId, cancellationToken) == DeviceReach.Hidden)
        {
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, "helper.not-found", HelperNotFoundMessage));
        }

        return Ok(helper);
    }

    /// <summary>Create a new helper.</summary>
    [HttpPost]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.HelpersManage)]
    [ProducesResponseType<HelperDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<HelperErrorResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<HelperErrorResponse>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<HelperDto>> Create(
        [FromBody] CreateHelperRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return BadRequest(new HelperErrorResponse("bad_request", "Request body is required."));

        if (!TryParseType(request.Type, out var typeEnum, out var typeError))
            return BadRequest(typeError);

        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var (body, _, refused) = await StoredFormAsync(request.ExpressionBody, alreadyStored: null, InvalidExpression, cancellationToken);
        if (refused is not null)
            return refused;

        try
        {
            var dto = await helperService.CreateAsync(
                new HelperCreateInput(
                    Guid.NewGuid(),
                    typeEnum,
                    request.Name ?? string.Empty,
                    request.DisplayName ?? string.Empty,
                    request.ValueJson ?? string.Empty,
                    request.ConfigJson ?? "{}",
                    request.AttachedToLogicalDeviceId,
                    userId,
                    ExpressionBody: body,
                    EvaluationDebounceMs: request.EvaluationDebounceMs,
                    ResultType: request.ResultType),
                cancellationToken);
            return CreatedAtAction(nameof(Get), new { id = dto.Id }, dto);
        }
        catch (HelperCycleDetectedException ex)
        {
            return UnprocessableEntity(new
            {
                error = "helper_cycle",
                cycle = ex.CyclePath,
            });
        }
        catch (HelperDuplicateNameDomainException ex)
        {
            return Conflict(new HelperErrorResponse("helper_name_conflict", ex.Message));
        }
        catch (HelperLimitReachedDomainException ex)
        {
            return BadRequest(new HelperErrorResponse("helper_limit_reached", ex.Message));
        }
        catch (HelperInvalidNameDomainException ex)
        {
            return BadRequest(new HelperErrorResponse("helper_invalid_name", ex.Message));
        }
        catch (HelperInvalidValueDomainException ex)
        {
            return BadRequest(new HelperErrorResponse(HelperInvalidValueKey, ex.Message));
        }
    }

    /// <summary>Update a helper's display name and config; the name is immutable, and a changed type is accepted only when
    /// every workflow version that depends on it still compiles (409 <c>helper_type_change_refused</c> lists what blocks it).</summary>
    [HttpPut("{id:guid}")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.HelpersManage)]
    [ProducesResponseType<HelperDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<HelperErrorResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<HelperTypeChangeRefusedResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HelperDto>> Update(
        Guid id,
        [FromBody] UpdateHelperRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.DisplayName))
            return BadRequest(new HelperErrorResponse(HelperInvalidValueKey, "Display name is required."));

        HelperType? newType = null;
        if (request.Type is not null)
        {
            if (!TryParseType(request.Type, out var parsedType, out var typeError))
                return BadRequest(typeError);
            newType = parsedType;
        }

        var (sentBody, refused) = await ChangedExpressionAsync(id, request, cancellationToken);
        if (refused is not null)
            return refused;

        try
        {
            var dto = await helperService.UpdateAsync(
                id,
                new HelperUpdateInput(
                    request.DisplayName,
                    request.ConfigJson ?? "{}",
                    ExpressionBody: sentBody,
                    EvaluationDebounceMs: request.EvaluationDebounceMs,
                    ResultType: request.ResultType,
                    Type: newType,
                    ValueJson: request.ValueJson),
                cancellationToken);
            return Ok(dto);
        }
        catch (HelperTypeChangeRefusedDomainException ex)
        {
            return Conflict(new HelperTypeChangeRefusedResponse(
                "helper_type_change_refused",
                ex.Message,
                [.. ex.Blockers.Select(b => new HelperTypeChangeBlockerDto(b.Code, b.Subject, b.Detail))]));
        }
        catch (HelperCycleDetectedException ex)
        {
            return UnprocessableEntity(new
            {
                error = "helper_cycle",
                cycle = ex.CyclePath,
            });
        }
        catch (HelperNotFoundDomainException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, HelperNotFoundMessage));
        }
        catch (HelperInvalidValueDomainException ex)
        {
            return BadRequest(new HelperErrorResponse(HelperInvalidValueKey, ex.Message));
        }
    }

    /// <summary>Delete a helper.</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = PermissionCodes.HelpersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await helperService.DeleteAsync(id, cancellationToken);
            return NoContent();
        }
        catch (HelperNotFoundDomainException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, HelperNotFoundMessage));
        }
    }

    /// <summary>Write a value to a helper. Validation depends on the helper type.</summary>
    [HttpPost("{id:guid}/value")]
    [Authorize(Policy = ReeveAuthorizationPolicies.HelpersControl)]
    [ProducesResponseType<HelperDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<HelperErrorResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HelperDto>> SetValue(
        Guid id,
        [FromBody] SetHelperValueRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ValueJson))
            return BadRequest(new HelperErrorResponse(HelperInvalidValueKey, "ValueJson is required."));

        var (helper, refused) = await ControllableAsync(id, cancellationToken);
        if (helper is null)
            return refused!;

        try
        {
            var change = await helperService.SetValueAsync(id, request.ValueJson, cancellationToken);
            return Ok(helper with { ValueJson = change.ValueJson, UpdatedAtUtc = change.UpdatedAtUtc, Version = change.Version });
        }
        catch (HelperNotFoundDomainException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, HelperNotFoundMessage));
        }
        catch (HelperInvalidValueDomainException ex)
        {
            var code = ex.Message.StartsWith("value_out_of_range", StringComparison.Ordinal)
                ? "value_out_of_range"
                : HelperInvalidValueKey;
            return BadRequest(new HelperErrorResponse(code, ex.Message));
        }
    }

    /// <summary>Increment a Counter helper. Non-counter helpers return 400 / not_a_counter.</summary>
    [HttpPost("{id:guid}/increment")]
    [Authorize(Policy = ReeveAuthorizationPolicies.HelpersControl)]
    [ProducesResponseType<HelperDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<HelperErrorResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HelperDto>> Increment(
        Guid id,
        [FromBody] IncrementHelperRequest request,
        CancellationToken cancellationToken)
    {
        var delta = request?.Delta ?? 1L;
        var (helper, refused) = await ControllableAsync(id, cancellationToken);
        if (helper is null)
            return refused!;

        try
        {
            var change = await helperService.IncrementAsync(id, delta, cancellationToken);
            return Ok(helper with { ValueJson = change.ValueJson, UpdatedAtUtc = change.UpdatedAtUtc, Version = change.Version });
        }
        catch (HelperNotFoundDomainException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, HelperNotFoundMessage));
        }
        catch (HelperNotACounterDomainException ex)
        {
            return BadRequest(new HelperErrorResponse("not_a_counter", ex.Message));
        }
    }

    private async Task<List<HelperDto>> VisibleAsync(IReadOnlyCollection<HelperDto> rows, CancellationToken cancellationToken)
    {
        var reach = await ReachOfAsync(
            rows.Select(h => h.AttachedToLogicalDeviceId).OfType<Guid>().ToHashSet(), cancellationToken);

        return [.. rows.Where(h => h.AttachedToLogicalDeviceId is not { } attached || reach[attached] != DeviceReach.Hidden)];
    }

    private async Task<(HelperDto? Helper, ActionResult? Refusal)> ControllableAsync(Guid id, CancellationToken cancellationToken)
    {
        var helper = await helperService.GetAsync(id, cancellationToken);
        if (helper == null)
            return (null, NotFound(CreateProblem(StatusCodes.Status404NotFound, HelperNotFoundMessage)));

        return await ReachOfAsync(helper.AttachedToLogicalDeviceId, cancellationToken) switch
        {
            DeviceReach.Hidden => (null, NotFound(CreateProblem(StatusCodes.Status404NotFound, HelperNotFoundMessage))),
            DeviceReach.ReadOnly => (null, StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, "The helper's device cannot be controlled by this user."))),
            _ => (helper, null),
        };
    }

    private async Task<(string? Body, ActionResult? Refusal)> ChangedExpressionAsync(
        Guid id, UpdateHelperRequest request, CancellationToken cancellationToken)
    {
        var sent = request.ExpressionBody;
        var stored = sent is not null && request.ResultType is null
            ? (await helperService.GetAsync(id, cancellationToken))?.ExpressionBody
            : null;
        if (stored is not null && sent!.Trim() == stored)
            return (null, null);

        var (body, _, refusal) = await StoredFormAsync(sent, stored, InvalidExpression, cancellationToken);
        return (body, refusal);
    }

    private async Task<(string? Body, HelperExpressionStorage.Stored? Form, ActionResult? Refusal)> StoredFormAsync(
        string? expressionBody,
        string? alreadyStored,
        Func<HelperExpressionStorage.Refused, ActionResult> unnamed,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expressionBody))
            return (expressionBody, null, null);

        var storage = await helperService.StoreExpressionAsync(expressionBody, ViewableAsync, cancellationToken);
        return storage switch
        {
            HelperExpressionStorage.Stored stored when stored.Body.Trim() == alreadyStored => (null, null, null),
            HelperExpressionStorage.Stored stored =>
                (stored.Body, stored, await RefuseHiddenDeviceReadsAsync(stored.Body, cancellationToken)),
            HelperExpressionStorage.Refused refused => (null, null, unnamed(refused)),
            _ => throw new InvalidOperationException($"Unknown expression storage {storage.GetType().Name}."),
        };
    }

    private BadRequestObjectResult InvalidExpression(HelperExpressionStorage.Refused refused) =>
        BadRequest(new HelperErrorResponse(HelperInvalidValueKey, MessageOf(refused)));

    private static string MessageOf(HelperExpressionStorage.Refused refused) => (refused.Reference, refused.Fault) switch
    {
        ({ Helper: null } named, HelperNameFault.None) => $"No device is named '{named.Device}'.",
        ({ Helper: null } named, HelperNameFault.Several) => $"More than one device is named '{named.Device}'.",
        (var named, HelperNameFault.None) => $"No helper '{named.Helper}' of a device named '{named.Device}' exists.",
        (var named, HelperNameFault.Several) => $"More than one helper '{named.Helper}' belongs to a device named '{named.Device}'.",
        _ => throw new InvalidOperationException($"Unknown name fault {refused.Fault}."),
    };

    private async Task<IReadOnlySet<Guid>> ViewableAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return new HashSet<Guid>();

        var context = await accessContexts.GetAsync(userId, cancellationToken);
        var withinPatScope = await authorizationService.FilterDevicesWithinPatScopeAsync(User, [.. deviceIds], cancellationToken);
        var now = systemClock.UtcNow;
        return deviceIds
            .Where(id => DeviceAccessContextProvider.ResolveAccess(context, id, now).CanView && withinPatScope.Contains(id))
            .ToHashSet();
    }

    /// <summary>
    /// An expression reads live device state, and a helper's value is visible to every helpers holder, so an expression
    /// may only read devices its author can see. Holding helpers.manage widens which helpers a user manages, never which
    /// devices they may read: a per-device hide holds here as it does on the device API. An id that leads nowhere is
    /// refused like a hidden one, so the answer does not say which ids exist.
    /// </summary>
    private async Task<ActionResult?> RefuseHiddenDeviceReadsAsync(string? expressionBody, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expressionBody))
            return null;

        return await helperService.ReadsOfExpressionAsync(expressionBody, cancellationToken) switch
        {
            HelperExpressionReads.UnknownId => RefusedRead(),
            HelperExpressionReads.Devices { Ids.Count: 0 } => null,
            HelperExpressionReads.Devices devices => await RefuseUnlessViewableAsync(devices.Ids, cancellationToken),
            var reads => throw new InvalidOperationException($"Unknown expression reads {reads.GetType().Name}."),
        };
    }

    private async Task<ActionResult?> RefuseUnlessViewableAsync(IReadOnlyCollection<Guid> referenced, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out _))
            return Unauthorized();

        var viewable = await ViewableAsync(referenced, cancellationToken);
        return referenced.Any(id => !viewable.Contains(id)) ? RefusedRead() : null;
    }

    private BadRequestObjectResult RefusedRead() =>
        BadRequest(new HelperErrorResponse(HelperInvalidValueKey, "The expression reads a device or helper that does not exist."));

    private async Task<DeviceReach> ReachOfAsync(Guid? attachedDeviceId, CancellationToken cancellationToken) =>
        attachedDeviceId is { } deviceId
            ? (await ReachOfAsync(new HashSet<Guid> { deviceId }, cancellationToken))[deviceId]
            : DeviceReach.Control;

    private async Task<IReadOnlyDictionary<Guid, DeviceReach>> ReachOfAsync(
        IReadOnlySet<Guid> deviceIds,
        CancellationToken cancellationToken)
    {
        if (deviceIds.Count == 0 || User.HasClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.HelpersManage))
            return deviceIds.ToDictionary(id => id, _ => DeviceReach.Control);

        if (!TryGetCurrentUserId(out var userId))
            return deviceIds.ToDictionary(id => id, _ => DeviceReach.Hidden);

        var context = await accessContexts.GetAsync(userId, cancellationToken);
        var withinPatScope = await authorizationService.FilterDevicesWithinPatScopeAsync(User, [.. deviceIds], cancellationToken);
        var now = systemClock.UtcNow;
        return deviceIds.ToDictionary(id => id, id =>
        {
            var access = DeviceAccessContextProvider.ResolveAccess(context, id, now);
            if (!access.CanView || !withinPatScope.Contains(id))
                return DeviceReach.Hidden;

            return access.CanControl ? DeviceReach.Control : DeviceReach.ReadOnly;
        });
    }

    private static bool TryParseType(string? raw, out HelperType type, out HelperErrorResponse error)
    {
        error = new HelperErrorResponse("helper_invalid_type", $"Unknown helper type '{raw}'.");
        if (string.IsNullOrWhiteSpace(raw))
        {
            type = default;
            return false;
        }
        if (Enum.TryParse(raw, ignoreCase: false, out HelperType parsed))
        {
            type = parsed;
            return true;
        }
        type = default;
        return false;
    }
}

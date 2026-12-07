using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Blueprints;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Application.Dashboard;
using Reeve.Application.Devices;
using Reeve.Application.Household;
using Reeve.Application.Locations;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Scenes;
using Reeve.Application.Utility;
using Reeve.Application.Widgets;
using Reeve.Application.Workloads;
using Reeve.Contracts.Cameras;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Core;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using WorkflowDraftChangedException = ReeveWorkflow.Editor.WorkflowDraftChangedException;
using WorkflowRevisionMismatchException = ReeveWorkflow.Editor.WorkflowRevisionMismatchException;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Api.ExceptionHandling;

internal sealed partial class DomainExceptionHandler(ILogger<DomainExceptionHandler> logger) : IExceptionHandler
{
    private const string GenericForbiddenDetail = "You do not have permission to perform this action.";

    private const string CompilationRetryAfterSeconds = "5";

    private const string RedisRetryAfterSeconds = "5";

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (statusCode, title) = MapException(exception);

        var isBclUnauthorized = exception is UnauthorizedAccessException && !IsDomainOriginated(exception);

        var isPermissionDenied = exception is PermissionDeniedException or BlueprintCSharpScriptApprovalRequiredException;

        var isRawPostgresException = exception is PostgresException;

        var isConcurrencyConflict = DatabaseContention.IsLostOptimisticRace(exception);

        var isClientDataDbUpdate = exception is DbUpdateException clientDataUpdate && IsClientDataException(clientDataUpdate);

        var isRedisOutage = IsRedisOutage(exception);

        if (isRedisOutage)
        {
            if (exception is RedisTimeoutException)
                logger.LogWarning(exception, "A Redis command timed out; {Method} {Path} answered 503.",
                    LogValue.Safe(httpContext.Request.Method), LogValue.Safe(httpContext.Request.Path.ToString()));
            else
                logger.LogWarning("Redis is unreachable; {Method} {Path} answered 503: {Reason}",
                    LogValue.Safe(httpContext.Request.Method), LogValue.Safe(httpContext.Request.Path.ToString()), exception.Message);
            httpContext.Response.Headers.RetryAfter = RedisRetryAfterSeconds;
        }
        else if (statusCode == StatusCodes.Status500InternalServerError)
        {
            logger.LogError(exception, "Unhandled exception on {Method} {Path}",
                LogValue.Safe(httpContext.Request.Method), LogValue.Safe(httpContext.Request.Path.ToString()));
        }
        else if (isBclUnauthorized)
        {
            logger.LogWarning(exception, "Non-domain UnauthorizedAccessException mapped to {StatusCode} on {Method} {Path}",
                statusCode, LogValue.Safe(httpContext.Request.Method), LogValue.Safe(httpContext.Request.Path.ToString()));
        }
        else
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var exceptionType = exception.GetType().Name;
                var method = LogValue.Safe(httpContext.Request.Method);
                var path = LogValue.Safe(httpContext.Request.Path.ToString());
                var constraint = DatabaseContention.FindProviderException<PostgresException>(exception)?.ConstraintName;
                LogExceptionMapped(logger, exceptionType, statusCode, method, path, exception.Message, constraint);
            }
        }

        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = CompilationDetail(exception) is { } compilationDetail ? compilationDetail
                : statusCode >= 500 || isBclUnauthorized
                ? null
                : isPermissionDenied ? GenericForbiddenDetail
                : isRawPostgresException || isClientDataDbUpdate ? "The request contained a value that could not be processed."
                : isConcurrencyConflict ? "The resource was modified by another request. Reload and try again."
                : exception is ArgumentException ? StripArgumentExceptionSuffix(exception.Message)
                : exception.Message,
            Instance = httpContext.Request.Path
        };
        problem.Extensions["traceId"] = httpContext.TraceIdentifier;
        if (exception is BuiltInAdministratorProtectedException)
        {
            problem.Extensions["errorCode"] = "built_in_administrator";
        }
        if (exception is BlueprintCSharpScriptApprovalRequiredException approvalRequired)
        {
            problem.Extensions["errorCode"] = BlueprintCSharpScriptApprovalRequiredException.ErrorCode;
            problem.Extensions["scriptNodeIds"] = approvalRequired.ScriptNodeIds;
        }
        if (exception is WidgetUpdateRefusedException updateRefused)
            problem.Extensions["errorCode"] = updateRefused.Code;
        if (exception is LocationReporterLimitException)
            problem.Extensions["errorCode"] = LocationReporterLimitException.ErrorCode;
        if (exception is AutomationBlockedByDeviceModelException)
            problem.Extensions["errorCode"] = "automation.blocked.device-model";
        if (exception is CapabilitySwitchedOffException switchedOff)
        {
            problem.Extensions["errorCode"] = CapabilitySwitchedOffException.ErrorCode;
            problem.Extensions["capability"] = switchedOff.Capability;
            problem.Extensions["setting"] = switchedOff.Setting;
        }
        if (exception is FeatureManagedException managed)
        {
            problem.Extensions["errorCode"] = FeatureManagedException.ErrorCode;
            problem.Extensions["feature"] = managed.Feature;
        }

        if (exception is ManagedWorkloadSettingsNotServedException notServed)
        {
            problem.Extensions["errorCode"] = ManagedWorkloadSettingsNotServedException.ErrorCode;
            problem.Extensions["feature"] = notServed.Feature;
            problem.Extensions["reason"] = notServed.Reason;
        }

        if (exception is WorkloadConsentRenewalRefusedException renewalRefused)
        {
            problem.Extensions["errorCode"] = renewalRefused.Code;
        }

        if (exception is WorkloadProviderSwitchPendingException switchPending)
        {
            problem.Extensions["errorCode"] = WorkloadProviderSwitchPendingException.ErrorCode;
            problem.Extensions["declaredTarget"] = switchPending.Pending.DeclaredTarget;
            problem.Extensions["activeProvider"] = switchPending.Pending.ActiveProvider;
            problem.Extensions["pendingCode"] = switchPending.Pending.Code;
            problem.Extensions["reason"] = switchPending.Pending.Reason;
        }

        AddCompilationMembers(problem, httpContext, exception);

        httpContext.Response.StatusCode = statusCode;

        await httpContext.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken);

        return true;
    }

    private static string? CompilationDetail(Exception exception) => exception switch
    {
        WorkflowDoesNotCompileException or WorkflowCompilationUnansweredException or WorkflowSaveNotPublishedException
            or WorkflowStartRefusedException or WorkflowStartFindingsException
            => exception.Message,
        CompilationFaultException => "Whether the workflow compiles could not be answered; nothing was done. Try again later.",
        _ => null,
    };

    private static void AddCompilationMembers(ProblemDetails problem, HttpContext httpContext, Exception exception)
    {
        switch (exception)
        {
            case WorkflowDoesNotCompileException refused:
                problem.Extensions[WorkflowDoesNotCompileException.ProblemExtension] = CompilationDiagnosticResponses.From(refused.Diagnostics);
                break;
            case BundleWorkflowRefusedException { Diagnostics.Count: > 0 } bundle:
                problem.Extensions[WorkflowDoesNotCompileException.ProblemExtension] = CompilationDiagnosticResponses.From(bundle.Diagnostics);
                break;
            case WorkflowStartFindingsException found:
                problem.Extensions[WorkflowStartFindingsException.ProblemExtension] = CompilationDiagnosticResponses.From(found.Diagnostics);
                break;
            case WorkflowSaveNotPublishedException { Answer: var answer }:
                problem.Extensions["workflow"] = answer.Workflow;
                problem.Extensions["outcome"] = answer.Outcome;
                problem.Extensions["versionId"] = answer.VersionId;
                problem.Extensions["versionNumber"] = answer.VersionNumber;
                problem.Extensions["diagnostics"] = answer.Diagnostics;
                problem.Extensions["droppedSecrets"] = answer.DroppedSecrets;
                problem.Extensions["versionPublished"] = answer.VersionPublished;
                problem.Extensions["publishDeferred"] = answer.PublishDeferred;
                httpContext.Response.Headers.RetryAfter = CompilationRetryAfterSeconds;
                break;
            case WorkflowCompilationUnansweredException or CompilationFaultException:
                httpContext.Response.Headers.RetryAfter = CompilationRetryAfterSeconds;
                break;
            case WorkflowRevisionMismatchException:
                problem.Extensions[WorkflowStartRefusedException.ProblemExtension] = WorkflowEditConflictCodes.RevisionMismatch;
                break;
            case WorkflowSaveRefusedException saveRefused:
                problem.Extensions[WorkflowStartRefusedException.ProblemExtension] = saveRefused.Code;
                break;
            case WorkflowStartRefusedException refused:
                problem.Extensions[WorkflowStartRefusedException.ProblemExtension] = refused.Code;
                if (refused.Code == WorkflowScriptingSwitch.RefusedStartCode)
                {
                    problem.Extensions["errorCode"] = CapabilitySwitchedOffException.ErrorCode;
                    problem.Extensions["capability"] = CapabilitySwitches.CSharpScripting.Capability;
                    problem.Extensions["setting"] = CapabilitySwitches.CSharpScripting.Setting;
                }

                if (refused.IsFault)
                    httpContext.Response.Headers.RetryAfter = CompilationRetryAfterSeconds;
                break;
        }
    }

    private static (int StatusCode, string Title) MapException(Exception exception) =>
        exception switch
        {
            ArgumentNullException => (StatusCodes.Status400BadRequest, "Bad Request"),
            ArgumentException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidWorkflowDefinitionException => (StatusCodes.Status400BadRequest, "Bad Request"),
            WorkflowDoesNotCompileException => (StatusCodes.Status400BadRequest, "Bad Request"),
            WorkflowStartFindingsException => (StatusCodes.Status400BadRequest, "Bad Request"),
            WorkflowValidationException => (StatusCodes.Status400BadRequest, "Bad Request"),
            WorkflowSaveRefusedException => (StatusCodes.Status400BadRequest, "Bad Request"),
            WorkflowImportMissingBlockTypesException => (StatusCodes.Status400BadRequest, "Bad Request"),
            WorkflowImportMissingWorkflowsException => (StatusCodes.Status400BadRequest, "Bad Request"),
            BundleWorkflowRefusedException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidTriggerTypeException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidBlockTypeException => (StatusCodes.Status400BadRequest, "Bad Request"),
            FormulaValidationException => (StatusCodes.Status400BadRequest, "Bad Request"),
            FormulaEvaluationException => (StatusCodes.Status400BadRequest, "Bad Request"),
            MissingVariableMappingException => (StatusCodes.Status400BadRequest, "Bad Request"),
            MissingScheduledCoefficientValueException => (StatusCodes.Status400BadRequest, "Bad Request"),
            ConfigFlowBackNotAllowedException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidLogicalDeviceOperationException => (StatusCodes.Status400BadRequest, "Bad Request"),
            LogicalDeviceMergeRejectedException => (StatusCodes.Status400BadRequest, "Bad Request"),
            LogicalDeviceDetachRejectedException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidBlueprintManifestException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidBlueprintRepositoryUrlException => (StatusCodes.Status400BadRequest, "Bad Request"),
            BlueprintInputBindingValidationException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidBlueprintInputSchemaException => (StatusCodes.Status400BadRequest, "Bad Request"),
            BlueprintContentMemberUnknownException => (StatusCodes.Status400BadRequest, "Bad Request"),
            BlueprintUpdateRequiresNewBindingsException => (StatusCodes.Status400BadRequest, "Bad Request"),
            BlueprintTamperedOrUnavailableException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidWidgetManifestException => (StatusCodes.Status400BadRequest, "Bad Request"),
            InvalidWidgetRepositoryUrlException => (StatusCodes.Status400BadRequest, "Bad Request"),

            InvalidCredentialsException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
            InvalidRefreshTokenException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
            InvalidBootstrapPasswordChangeTokenException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
            TotpWrongCodeException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
            TotpBackupCodeInvalidException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
            WebAuthnVerificationException => (StatusCodes.Status401Unauthorized, "Unauthorized"),
            TotpResetTokenInvalidException => (StatusCodes.Status401Unauthorized, "Unauthorized"),

            UnauthorizedAccessException => (StatusCodes.Status403Forbidden, "Forbidden"),
            LocalLoginDisabledException => (StatusCodes.Status403Forbidden, "Forbidden"),
            LogicalDeviceForbiddenException => (StatusCodes.Status403Forbidden, "Forbidden"),
            RoleMutationNotAllowedException => (StatusCodes.Status403Forbidden, "Forbidden"),
            DeleteRoleNotAllowedException => (StatusCodes.Status403Forbidden, "Forbidden"),
            BootstrapPasswordChangeNotRequiredException => (StatusCodes.Status403Forbidden, "Forbidden"),
            DashboardAccessDeniedException => (StatusCodes.Status403Forbidden, "Forbidden"),
            ConfigFlowAccessDeniedException => (StatusCodes.Status403Forbidden, "Forbidden"),
            WorkflowScriptingPermissionException => (StatusCodes.Status403Forbidden, "Forbidden"),
            BlueprintCSharpScriptApprovalRequiredException => (StatusCodes.Status403Forbidden, "Forbidden"),
            WorkflowStartRefusedException { IsFault: false, Code: WorkflowScriptingSwitch.RefusedStartCode } => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowStartRefusedException { IsFault: false, Code: NativeBlockRetirements.RefusedStartCode } => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowStartRefusedException { IsFault: false } => (StatusCodes.Status403Forbidden, "Forbidden"),

            UserNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            RoleNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            WorkflowNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            AutomationBlockedByDeviceModelException => (StatusCodes.Status409Conflict, "Conflict"),
            AutomationNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            AutomationFolderNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            AutomationTriggerNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            WorkflowExecutionNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            RoomNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            BabyMonitorProfileNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            LogicalDeviceNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            DeviceSourceNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            MergeSuggestionNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            UtilityMeterNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            TariffPlanNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            TariffVariableNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            TariffComponentNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            TariffFormulaNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            ScheduledCoefficientRuleNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            SceneNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            DashboardNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            WidgetNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            WidgetRepositoryNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            WidgetInstallationNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            WidgetUpdateRefusedException => (StatusCodes.Status409Conflict, "Conflict"),
            OidcProviderNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            ExternalIdentityLinkNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            WebAuthnCredentialNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            PluginTypeNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            PluginInstanceNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            ConfigFlowNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            BlueprintNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            BlueprintRepositoryNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),
            BlueprintInstallationNotFoundException => (StatusCodes.Status404NotFound, "Not Found"),

            FeatureManagedException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkloadProviderSwitchPendingException => (StatusCodes.Status409Conflict, "Conflict"),
            ManagedWorkloadSettingsNotServedException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            CapabilitySwitchedOffException => (StatusCodes.Status409Conflict, "Conflict"),
            HomeNotConfiguredException => (StatusCodes.Status409Conflict, "Conflict"),
            DuplicateResourceException => (StatusCodes.Status409Conflict, "Conflict"),
            LocationReporterLimitException => (StatusCodes.Status409Conflict, "Conflict"),
            BuiltInAdministratorProtectedException => (StatusCodes.Status409Conflict, "Conflict"),
            BabyMonitorProfileConflictException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowInUseException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowHasActiveExecutionsException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowDraftChangedException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowRevisionMismatchException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowHasBlueprintInstallationException => (StatusCodes.Status409Conflict, "Conflict"),
            PluginTypeHasInstancesException => (StatusCodes.Status409Conflict, "Conflict"),
            PluginUpdateInProgressException => (StatusCodes.Status409Conflict, "Conflict"),
            PluginInstanceDeletingException => (StatusCodes.Status409Conflict, "Conflict"),
            PluginInstanceDeleteUnfinishedException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkflowConcurrencyException => (StatusCodes.Status409Conflict, "Conflict"),

            WorkloadConcurrencyConflictException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkloadConsentRenewalRefusedException => (StatusCodes.Status409Conflict, "Conflict"),
            WorkloadParameterReferenceResolutionException => (StatusCodes.Status422UnprocessableEntity, "Unprocessable Entity"),

            DbUpdateConcurrencyException when DatabaseContention.IsLostOptimisticRace(exception)
                => (StatusCodes.Status409Conflict, "Conflict"),

            HelperCycleDetectedException => (StatusCodes.Status422UnprocessableEntity, "Unprocessable Entity"),

            LoginAddressBlockedException => (StatusCodes.Status429TooManyRequests, "Too Many Requests"),
            TotpRateLimitedException => (StatusCodes.Status429TooManyRequests, "Too Many Requests"),
            TotpLockedException => (StatusCodes.Status429TooManyRequests, "Too Many Requests"),
            ConfigFlowCapExceededException => (StatusCodes.Status429TooManyRequests, "Too Many Requests"),
            CameraViewerLimitExceededException => (StatusCodes.Status429TooManyRequests, "Too Many Requests"),
            CameraEventMediaLimitExceededException => (StatusCodes.Status429TooManyRequests, "Too Many Requests"),

            WebAuthnNotConfiguredException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            ObjectStorageUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            PluginTypeNotLoadedException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            WorkflowCompilationUnansweredException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            WorkflowStartRefusedException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            CompilationFaultException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            WorkflowSaveNotPublishedException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),
            RedisConnectionException or RedisTimeoutException => (StatusCodes.Status503ServiceUnavailable, "Service Unavailable"),

            DbUpdateException dbUpdate when IsClientDataException(dbUpdate)
                => (StatusCodes.Status400BadRequest, "Bad Request"),

            PostgresException { SqlState: "22021" or "22P05" or "22001" or "22007" or "22008" or "22003" or "22P02" }
                => (StatusCodes.Status400BadRequest, "Bad Request"),

            _ => (StatusCodes.Status500InternalServerError, "An error occurred processing your request")
        };

    private static bool IsRedisOutage(Exception exception) => exception is RedisConnectionException or RedisTimeoutException;

    private static readonly string[] FirstPartyRootNamespaces = ["Reeve", "ReeveWorkflow"];

    private static bool IsDomainOriginated(Exception exception) =>
        exception is PermissionDeniedException || IsFirstPartyNamespace(exception.GetType().Namespace);

    internal static bool IsFirstPartyNamespace(string? ns)
    {
        if (ns is null)
        {
            return false;
        }

        foreach (var root in FirstPartyRootNamespaces)
        {
            if (ns.StartsWith(root, StringComparison.Ordinal)
                && (ns.Length == root.Length || ns[root.Length] == '.'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsClientDataException(DbUpdateException exception)
    {
        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is PostgresException { SqlState: { Length: >= 2 } sqlState }
                && sqlState.StartsWith("22", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripArgumentExceptionSuffix(string message)
    {
        const string marker = " (Parameter '";
        var idx = message.LastIndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? message[..idx] : message;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{ExceptionType} mapped to {StatusCode} on {Method} {Path}: {Reason} {Constraint}")]
    private static partial void LogExceptionMapped(ILogger logger, string exceptionType, int statusCode, string? method, string? path, string reason, string? constraint);
}

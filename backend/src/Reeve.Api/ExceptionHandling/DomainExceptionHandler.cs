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
using Reeve.Application.Generations;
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
using WorkflowHostStartingException = Reeve.Application.Workflows.WorkflowHostStartingException;
using Reeve.Application.Workflows;
using ReeveWorkflow.Machine.Kernel;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.ExceptionHandling;

internal sealed partial class DomainExceptionHandler(ILogger<DomainExceptionHandler> logger) : IExceptionHandler
{
    private const string ErrorCodeKey = "errorCode";
    private const string BadRequestTitle = "Bad Request";
    private const string UnauthorizedTitle = "Unauthorized";
    private const string ForbiddenTitle = "Forbidden";
    private const string ConflictTitle = "Conflict";
    private const string NotFoundTitle = "Not Found";
    private const string ServiceUnavailableTitle = "Service Unavailable";
    private const string GatewayTimeoutTitle = "Gateway Timeout";
    private const string TooManyRequestsTitle = "Too Many Requests";

    private const string GenericForbiddenDetail = "You do not have permission to perform this action.";

    private const string CompilationRetryAfterSeconds = "5";

    private const string DatabaseUnavailableCode = "database_unavailable";

    private const string DatabaseUnavailableDetail = "The database is not answering. Try again in a moment.";

    private const string DatabaseRetryAfterSeconds = "5";

    private const string UniqueViolationDetail =
        "A value that must be unique is already taken. Reload and try again with another one.";

    private const string ForeignKeyViolationDetail =
        "The change conflicts with related data: something it refers to does not exist, or something it would remove is still in use. Reload and try again.";

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (statusCode, title) = MapException(exception);

        var isDatabaseOutage = statusCode == StatusCodes.Status500InternalServerError && DatabaseContention.IsDatabaseOutage(exception);
        if (isDatabaseOutage)
        {
            (statusCode, title) = (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle);
        }

        var violation = statusCode == StatusCodes.Status500InternalServerError ? FindConstraintViolation(exception) : null;
        if (violation is not null)
        {
            (statusCode, title) = (StatusCodes.Status409Conflict, ConflictTitle);
        }

        var isBclUnauthorized = exception is UnauthorizedAccessException && !IsDomainOriginated(exception);

        var isPermissionDenied = exception is PermissionDeniedException or BlueprintCSharpScriptApprovalRequiredException;

        var isRawPostgresException = exception is PostgresException;

        var isConcurrencyConflict = DatabaseContention.IsLostOptimisticRace(exception);

        var isClientDataDbUpdate = exception is DbUpdateException clientDataUpdate && IsClientDataException(clientDataUpdate);

        if (isDatabaseOutage)
        {
            logger.LogWarning(exception, "The database does not answer; {Method} {Path} answered 503.",
                LogValue.Safe(httpContext.Request.Method), LogValue.Safe(httpContext.Request.Path.ToString()));
        }
        else if (violation is not null)
        {
            logger.LogWarning(exception, "{Method} {Path} broke the database constraint {Constraint} and answered 409.",
                LogValue.Safe(httpContext.Request.Method), LogValue.Safe(httpContext.Request.Path.ToString()), violation.ConstraintName);
        }
        else
        {
            LogHandled(httpContext, exception, statusCode, isBclUnauthorized);
        }

        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = ProblemDetail(exception, statusCode, isBclUnauthorized, isPermissionDenied, isRawPostgresException, isClientDataDbUpdate, isConcurrencyConflict),
            Instance = httpContext.Request.Path
        };
        problem.Extensions["traceId"] = httpContext.TraceIdentifier;
        AddErrorExtensions(problem, exception);

        if (isDatabaseOutage)
        {
            problem.Detail = DatabaseUnavailableDetail;
            problem.Extensions[ErrorCodeKey] = DatabaseUnavailableCode;
            httpContext.Response.Headers.RetryAfter = DatabaseRetryAfterSeconds;
        }

        if (violation is not null)
        {
            problem.Detail = violation.SqlState == PostgresErrorCodes.UniqueViolation ? UniqueViolationDetail : ForeignKeyViolationDetail;
        }

        AddCompilationMembers(problem, httpContext, exception);

        AddRetryAfter(httpContext, exception);

        httpContext.Response.StatusCode = statusCode;

        await httpContext.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken);

        return true;
    }

    private static PostgresException? FindConstraintViolation(Exception exception) =>
        DatabaseContention.FindProviderException<PostgresException>(exception) is
        {
            SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation,
        } violation
            ? violation
            : null;

    private static void AddRetryAfter(HttpContext httpContext, Exception exception)
    {
        if (exception is WorkflowHostStartingException)
        {
            httpContext.Response.Headers.RetryAfter = WorkflowHostStartingException.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (exception is WebhookUnavailableException)
        {
            httpContext.Response.Headers.RetryAfter = WebhookUnavailableException.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private void LogHandled(HttpContext httpContext, Exception exception, int statusCode, bool isBclUnauthorized)
    {
        if (statusCode == StatusCodes.Status500InternalServerError)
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
    }

    private static string? ProblemDetail(Exception exception, int statusCode, bool isBclUnauthorized, bool isPermissionDenied,
        bool isRawPostgresException, bool isClientDataDbUpdate, bool isConcurrencyConflict)
    {
        if (CompilationDetail(exception) is { } compilationDetail) return compilationDetail;
        if (exception is PluginOperationUnconfirmedException or PluginPoolUnreachableException or WorkflowHostStartingException
            or WorkflowStartUnansweredException or WorkflowOutcomeLostException
            or ConfigurationNotLoadedException or WebhookUnavailableException) return exception.Message;
        if (statusCode >= 500 || isBclUnauthorized) return null;
        if (isPermissionDenied) return GenericForbiddenDetail;
        if (isRawPostgresException || isClientDataDbUpdate) return "The request contained a value that could not be processed.";
        if (isConcurrencyConflict) return "The resource was modified by another request. Reload and try again.";
        if (exception is ArgumentException) return StripArgumentExceptionSuffix(exception.Message);
        return exception.Message;
    }

    private static void AddErrorExtensions(ProblemDetails problem, Exception exception)
    {
        if (exception is BuiltInAdministratorProtectedException)
        {
            problem.Extensions[ErrorCodeKey] = "built_in_administrator";
        }
        if (exception is BlueprintCSharpScriptApprovalRequiredException approvalRequired)
        {
            problem.Extensions[ErrorCodeKey] = BlueprintCSharpScriptApprovalRequiredException.ErrorCode;
            problem.Extensions["scriptNodeIds"] = approvalRequired.ScriptNodeIds;
        }
        if (exception is Reeve.Application.Repositories.RepositoryCredentialAttachRefusedException attachRefused)
            problem.Extensions[ErrorCodeKey] = attachRefused.Reason;
        if (exception is PluginOperationUnconfirmedException)
            problem.Extensions[ErrorCodeKey] = PluginOperationUnconfirmedException.ErrorCode;
        if (exception is PluginPoolUnreachableException)
            problem.Extensions[ErrorCodeKey] = PluginPoolUnreachableException.ErrorCode;
        if (exception is WorkflowHostStartingException)
            problem.Extensions[ErrorCodeKey] = WorkflowHostStartingException.ErrorCode;
        if (exception is WidgetUpdateRefusedException updateRefused)
            problem.Extensions[ErrorCodeKey] = updateRefused.Code;
        if (exception is WidgetSdkIncompatibleException widgetSdk)
        {
            problem.Extensions[ErrorCodeKey] = widgetSdk.Reason;
            problem.Extensions["requiredSdkVersion"] = widgetSdk.RequiredSdkVersion;
            problem.Extensions["providedSdkVersion"] = widgetSdk.ProvidedSdkVersion;
        }
        if (exception is LocationReporterLimitException)
            problem.Extensions[ErrorCodeKey] = LocationReporterLimitException.ErrorCode;
        if (exception is CapabilitySwitchedOffException switchedOff)
        {
            problem.Extensions[ErrorCodeKey] = CapabilitySwitchedOffException.ErrorCode;
            problem.Extensions["capability"] = switchedOff.Capability;
            problem.Extensions["setting"] = switchedOff.Setting;
        }
        AddManagedErrorExtensions(problem, exception);
        AddWorkflowRunExtensions(problem, exception);
    }

    private static void AddWorkflowRunExtensions(ProblemDetails problem, Exception exception)
    {
        switch (exception)
        {
            case WorkflowStartUnansweredException unanswered:
                AddRunIdentity(problem, unanswered.Code, unanswered.WorkflowId, unanswered.ExecutionId);
                break;
            case WorkflowOutcomeLostException lost:
                AddRunIdentity(problem, WorkflowOutcomeLostException.ErrorCode, lost.WorkflowId, lost.ExecutionId);
                break;
        }
    }

    private static void AddRunIdentity(ProblemDetails problem, string code, Guid workflowId, Guid executionId)
    {
        problem.Extensions[ErrorCodeKey] = code;
        problem.Extensions["workflowId"] = workflowId;
        problem.Extensions["executionId"] = executionId;
    }

    private static void AddManagedErrorExtensions(ProblemDetails problem, Exception exception)
    {
        if (exception is FeatureManagedException managed)
        {
            problem.Extensions[ErrorCodeKey] = FeatureManagedException.ErrorCode;
            problem.Extensions["feature"] = managed.Feature;
        }

        if (exception is WorkloadConsentRenewalRefusedException renewalRefused)
        {
            problem.Extensions[ErrorCodeKey] = renewalRefused.Code;
        }

        if (exception is Reeve.Infrastructure.Applications.ApplicationRefusedException applicationRefused)
        {
            problem.Extensions[ErrorCodeKey] = applicationRefused.Code;
        }

        if (exception is WorkloadProviderSwitchPendingException switchPending)
        {
            problem.Extensions[ErrorCodeKey] = WorkloadProviderSwitchPendingException.ErrorCode;
            problem.Extensions["declaredTarget"] = switchPending.Pending.DeclaredTarget;
            problem.Extensions["activeProvider"] = switchPending.Pending.ActiveProvider;
            problem.Extensions["pendingCode"] = switchPending.Pending.Code;
            problem.Extensions["reason"] = switchPending.Pending.Reason;
        }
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
                    problem.Extensions[ErrorCodeKey] = CapabilitySwitchedOffException.ErrorCode;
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
            ArgumentNullException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            ArgumentException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidWorkflowDefinitionException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            WorkflowDoesNotCompileException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            WorkflowStartFindingsException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            WorkflowValidationException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            WorkflowSaveRefusedException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            WorkflowImportMissingBlockTypesException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            WorkflowImportMissingWorkflowsException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            BundleWorkflowRefusedException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidTriggerTypeException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidBlockTypeException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            FormulaValidationException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            FormulaEvaluationException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            MissingVariableMappingException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            MissingScheduledCoefficientValueException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            ConfigFlowBackNotAllowedException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidLogicalDeviceOperationException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            LogicalDeviceMergeRejectedException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            LogicalDeviceDetachRejectedException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidBlueprintManifestException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidBlueprintRepositoryUrlException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            BlueprintInputBindingValidationException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidBlueprintInputSchemaException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            BlueprintContentMemberUnknownException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            BlueprintUpdateRequiresNewBindingsException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            BlueprintTamperedOrUnavailableException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidWidgetManifestException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            InvalidWidgetRepositoryUrlException => (StatusCodes.Status400BadRequest, BadRequestTitle),
            Reeve.Application.Repositories.RepositoryCredentialAttachRefusedException => (StatusCodes.Status400BadRequest, BadRequestTitle),

            InvalidCredentialsException => (StatusCodes.Status401Unauthorized, UnauthorizedTitle),
            InvalidRefreshTokenException => (StatusCodes.Status401Unauthorized, UnauthorizedTitle),
            InvalidBootstrapPasswordChangeTokenException => (StatusCodes.Status401Unauthorized, UnauthorizedTitle),
            TotpWrongCodeException => (StatusCodes.Status401Unauthorized, UnauthorizedTitle),
            TotpBackupCodeInvalidException => (StatusCodes.Status401Unauthorized, UnauthorizedTitle),
            WebAuthnVerificationException => (StatusCodes.Status401Unauthorized, UnauthorizedTitle),
            TotpResetTokenInvalidException => (StatusCodes.Status401Unauthorized, UnauthorizedTitle),

            UnauthorizedAccessException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            LocalLoginDisabledException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            LogicalDeviceForbiddenException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            RoleMutationNotAllowedException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            DeleteRoleNotAllowedException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            BootstrapPasswordChangeNotRequiredException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            DashboardAccessDeniedException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            ConfigFlowAccessDeniedException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            WorkflowScriptingPermissionException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            BlueprintCSharpScriptApprovalRequiredException => (StatusCodes.Status403Forbidden, ForbiddenTitle),
            WorkflowStartRefusedException { IsFault: false, Code: MachineKernelRules.RunEndsAtStart } => (StatusCodes.Status400BadRequest, BadRequestTitle),
            WorkflowStartUnansweredException { Kind: WorkflowStartUnansweredKind.Undecided } => (StatusCodes.Status504GatewayTimeout, GatewayTimeoutTitle),
            WorkflowStartUnansweredException { Kind: WorkflowStartUnansweredKind.NotStored } => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            WorkflowStartUnansweredException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowOutcomeLostException => (StatusCodes.Status504GatewayTimeout, GatewayTimeoutTitle),
            WorkflowStartRefusedException { IsFault: false, Code: WorkflowScriptingSwitch.RefusedStartCode } => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowStartRefusedException { IsFault: false, Code: NativeBlockRetirements.RefusedStartCode } => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowStartRefusedException { IsFault: false, Code: WorkflowScriptingSwitch.PluginMissingStartCode } => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowStartRefusedException { IsFault: false } => (StatusCodes.Status403Forbidden, ForbiddenTitle),

            UserNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            RoleNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            WorkflowNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            AutomationNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            AutomationFolderNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            AutomationTriggerNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            WorkflowExecutionNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            RoomNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            BabyMonitorProfileNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            LogicalDeviceNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            DeviceSourceNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            MergeSuggestionNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            UtilityMeterNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            TariffPlanNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            TariffVariableNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            TariffComponentNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            TariffFormulaNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            ScheduledCoefficientRuleNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            SceneNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            DashboardNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            WidgetNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            WidgetRepositoryNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            WidgetInstallationNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            WidgetUpdateRefusedException => (StatusCodes.Status409Conflict, ConflictTitle),
            WidgetSdkIncompatibleException => (StatusCodes.Status409Conflict, ConflictTitle),
            WidgetRepositoryInUseException => (StatusCodes.Status409Conflict, ConflictTitle),
            OidcProviderNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            ExternalIdentityLinkNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            WebAuthnCredentialNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            PluginTypeNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            PluginInstanceNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            Reeve.Infrastructure.Applications.ApplicationNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            ConfigFlowNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            BlueprintNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            BlueprintRepositoryNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            BlueprintInstallationNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            BlueprintRollbackVersionNotFoundException => (StatusCodes.Status404NotFound, NotFoundTitle),
            BlueprintRollbackInstallationRequiredException => (StatusCodes.Status409Conflict, ConflictTitle),
            BlueprintRollbackInputsRequiredException => (StatusCodes.Status409Conflict, ConflictTitle),

            FeatureManagedException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkloadProviderSwitchPendingException => (StatusCodes.Status409Conflict, ConflictTitle),
            PluginWorkloadsNotCreatedException => (StatusCodes.Status409Conflict, ConflictTitle),
            CapabilitySwitchedOffException => (StatusCodes.Status409Conflict, ConflictTitle),
            HomeNotConfiguredException => (StatusCodes.Status409Conflict, ConflictTitle),
            DuplicateResourceException => (StatusCodes.Status409Conflict, ConflictTitle),
            LocationReporterLimitException => (StatusCodes.Status409Conflict, ConflictTitle),
            BuiltInAdministratorProtectedException => (StatusCodes.Status409Conflict, ConflictTitle),
            BabyMonitorProfileConflictException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowInUseException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowHasActiveExecutionsException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowDraftChangedException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowRevisionMismatchException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowHasBlueprintInstallationException => (StatusCodes.Status409Conflict, ConflictTitle),
            PluginTypeHasInstancesException => (StatusCodes.Status409Conflict, ConflictTitle),
            PluginUpdateInProgressException => (StatusCodes.Status409Conflict, ConflictTitle),
            PluginInstanceDeletingException => (StatusCodes.Status409Conflict, ConflictTitle),
            PluginInstanceDeleteRunningException => (StatusCodes.Status409Conflict, ConflictTitle),
            PluginInstanceDeleteUnfinishedException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkflowConcurrencyException => (StatusCodes.Status409Conflict, ConflictTitle),

            WorkloadConcurrencyConflictException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkloadConsentRenewalRefusedException => (StatusCodes.Status409Conflict, ConflictTitle),
            Reeve.Infrastructure.Applications.ApplicationRefusedException => (StatusCodes.Status409Conflict, ConflictTitle),
            WorkloadParameterReferenceResolutionException => (StatusCodes.Status422UnprocessableEntity, "Unprocessable Entity"),

            DbUpdateConcurrencyException when DatabaseContention.IsLostOptimisticRace(exception)
                => (StatusCodes.Status409Conflict, ConflictTitle),

            HelperCycleDetectedException => (StatusCodes.Status422UnprocessableEntity, "Unprocessable Entity"),

            LoginAddressBlockedException => (StatusCodes.Status429TooManyRequests, TooManyRequestsTitle),
            TotpRateLimitedException => (StatusCodes.Status429TooManyRequests, TooManyRequestsTitle),
            TotpLockedException => (StatusCodes.Status429TooManyRequests, TooManyRequestsTitle),
            CameraViewerLimitExceededException => (StatusCodes.Status429TooManyRequests, TooManyRequestsTitle),
            CameraEventMediaLimitExceededException => (StatusCodes.Status429TooManyRequests, TooManyRequestsTitle),

            WebAuthnNotConfiguredException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            ObjectStorageUnavailableException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            PluginTypeNotLoadedException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            PluginPoolUnreachableException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            ConfigurationNotLoadedException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            WebhookUnavailableException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            WorkflowHostStartingException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            PluginOperationUnconfirmedException => (StatusCodes.Status504GatewayTimeout, GatewayTimeoutTitle),
            WorkflowCompilationUnansweredException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            WorkflowStartRefusedException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            CompilationFaultException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),
            WorkflowSaveNotPublishedException => (StatusCodes.Status503ServiceUnavailable, ServiceUnavailableTitle),

            DbUpdateException dbUpdate when IsClientDataException(dbUpdate)
                => (StatusCodes.Status400BadRequest, BadRequestTitle),

            PostgresException { SqlState: "22021" or "22P05" or "22001" or "22007" or "22008" or "22003" or "22P02" }
                => (StatusCodes.Status400BadRequest, BadRequestTitle),

            _ => (StatusCodes.Status500InternalServerError, "An error occurred processing your request")
        };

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

using System.Reflection;
using System.Net.Sockets;
using System.Text.Json;
using Contoso.Reeve.Plugin;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Reeve.Api.ExceptionHandling;
using NSubstitute;
using Reeve.Application;
using Reeve.Contracts;
using Reeve.Contracts.Cameras;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Application.Automations;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Application.Widgets;
using Reeve.Application.Workflows;
using ReeveWorkflow.Machine.Kernel;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using ReeveWorkflowKit.Vendor;

namespace Reeve.Api.Tests.ExceptionHandling;

public sealed class DomainExceptionHandlerTests
{
    private const string InternalHost = "qz-store-host";

    [Fact]
    public async Task An_import_that_calls_a_workflow_this_host_lacks_answers_400_naming_it()
    {
        var missing = Guid.NewGuid().ToString();

        var (context, body) = await HandleRawAsync(new WorkflowImportMissingWorkflowsException([missing]));

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("detail").GetString().Should().Contain(missing);
    }

    public static TheoryData<Exception, int, string> RunsWithoutAKnownEnd()
    {
        var workflowId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        return new TheoryData<Exception, int, string>
        {
            {
                WorkflowStartUnansweredException.OutcomeUnknown(workflowId, runId, new TimeoutException()),
                StatusCodes.Status504GatewayTimeout, "workflow_start_undecided"
            },
            { WorkflowStartUnansweredException.RunGone(workflowId, runId), StatusCodes.Status409Conflict, "workflow_run_gone" },
            { WorkflowStartUnansweredException.NotStored(workflowId, runId), StatusCodes.Status503ServiceUnavailable, "workflow_start_not_stored" },
            { new WorkflowOutcomeLostException(workflowId, runId, null), StatusCodes.Status504GatewayTimeout, "child_outcome_lost" },
        };
    }

    [Theory]
    [MemberData(nameof(RunsWithoutAKnownEnd))]
    public async Task A_run_without_a_known_end_answers_with_the_ids_to_look_it_up_by(Exception thrown, int status, string code)
    {
        var (context, body) = await HandleRawAsync(thrown);

        context.Response.StatusCode.Should().Be(status);
        context.Response.Headers.ContainsKey("Retry-After").Should().BeFalse();
        body.GetProperty("errorCode").GetString().Should().Be(code);
        body.GetProperty("detail").GetString().Should().Be(thrown.Message);
        body.TryGetProperty("workflowId", out _).Should().BeTrue();
        body.TryGetProperty("executionId", out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_start_of_a_workflow_with_nothing_to_run_answers_400_with_its_code()
    {
        var (context, body) = await HandleRawAsync(new ReeveWorkflow.Core.Execution.WorkflowStartRefusedException(
            Guid.NewGuid(), MachineKernelRules.RunEndsAtStart, "no blocks to run"));

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("code").GetString().Should().Be(MachineKernelRules.RunEndsAtStart);
    }

    [Fact]
    public async Task An_expected_refusal_logs_one_information_line_without_the_exception_and_a_fault_logs_it_as_an_error()
    {
        var logger = new CapturingLogger();
        var handler = new DomainExceptionHandler(logger);

        await handler.TryHandleAsync(new DefaultHttpContext(), new FeatureManagedException("rooms"), CancellationToken.None);
        await handler.TryHandleAsync(new DefaultHttpContext(), new InvalidOperationException("boom"), CancellationToken.None);

        logger.Entries.Should().HaveCount(2);
        logger.Entries[0].Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Information);
        logger.Entries[0].Exception.Should().BeNull();
        logger.Entries[0].Message.Should().Contain("409").And.Contain(nameof(FeatureManagedException));
        logger.Entries[1].Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Error);
        logger.Entries[1].Exception.Should().BeOfType<InvalidOperationException>();
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<DomainExceptionHandler>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public async Task TryHandleAsync_maps_DuplicateResourceException_to_409()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var httpContext = new DefaultHttpContext();
        var exception = new DuplicateResourceException("A resource with this name already exists.");

        var handled = await handler.TryHandleAsync(httpContext, exception, CancellationToken.None);

        handled.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Theory]
    [MemberData(nameof(WidgetUpdateRefusals))]
    public async Task A_refused_widget_update_answers_409_with_its_reason_code(WidgetUpdateRefusedException refusal)
    {
        var (context, body) = await HandleRawAsync(refusal);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("errorCode").GetString().Should().Be(refusal.Code);
    }

    public static TheoryData<WidgetUpdateRefusedException> WidgetUpdateRefusals() => new()
    {
        WidgetUpdateRefusedException.NotListed("clock"),
        WidgetUpdateRefusedException.UpToDate("clock", "1.0.0"),
    };

    [Theory]
    [InlineData("sdk_too_old")]
    [InlineData("sdk_major_mismatch")]
    public async Task A_widget_the_sdk_does_not_meet_answers_409_with_its_reason_code_and_both_versions(string reason)
    {
        var refusal = new WidgetSdkIncompatibleException(reason, "Widget 'Clock' needs Reeve SDK 2.5.0.", "2.5.0", "2.0.0");

        var (context, body) = await HandleRawAsync(refusal);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("errorCode").GetString().Should().Be(reason);
        body.GetProperty("requiredSdkVersion").GetString().Should().Be("2.5.0");
        body.GetProperty("providedSdkVersion").GetString().Should().Be("2.0.0");
        body.GetProperty("detail").GetString().Should().Be(refusal.Message);
    }

    [Fact]
    public async Task A_location_report_over_the_reporter_limit_answers_409_with_the_limit_code_and_a_lost_race_answers_409_without_it()
    {
        var (limitContext, limit) = await HandleRawAsync(new Reeve.Application.Locations.LocationReporterLimitException(10));
        var (raceContext, race) = await HandleRawAsync(new DbUpdateConcurrencyException("expected to affect 1 row(s), but actually affected 0"));

        limitContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        limit.GetProperty("errorCode").GetString().Should().Be(LocationErrorCodes.ReporterLimitReached);
        raceContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        race.TryGetProperty("errorCode", out _).Should().BeFalse("a phone must not read a transient race as the reporter limit");
    }

    [Fact]
    public async Task A_managed_feature_refusal_answers_409_problem_json_with_its_code_and_feature()
    {
        var (context, body) = await HandleRawAsync(new FeatureManagedException("egress"));

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context.Response.ContentType.Should().Be("application/problem+json");
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("egress");
    }

    [Fact]
    public async Task A_pending_provider_switch_refusal_answers_409_problem_json_with_the_target_the_active_provider_and_the_reason()
    {
        var pending = new Reeve.Application.Workloads.WorkloadProviderSwitchPending(
            "kubernetes", "docker", "provider_switch_blocked", "Instances still run on docker.", null);

        var (context, body) = await HandleRawAsync(new Reeve.Application.Workloads.WorkloadProviderSwitchPendingException(pending));

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context.Response.ContentType.Should().Be("application/problem+json");
        body.GetProperty("errorCode").GetString().Should().Be("provider_switch_pending");
        body.GetProperty("declaredTarget").GetString().Should().Be("kubernetes");
        body.GetProperty("activeProvider").GetString().Should().Be("docker");
        body.GetProperty("pendingCode").GetString().Should().Be("provider_switch_blocked");
        body.GetProperty("reason").GetString().Should().Be("Instances still run on docker.");
    }

    [Theory]
    [InlineData(Reeve.Application.Workloads.WorkloadConsentRenewalRefusedException.RequirementsChanged)]
    [InlineData(Reeve.Application.Workloads.WorkloadConsentRenewalRefusedException.ReinstallRequired)]
    public async Task A_refused_workload_consent_renewal_answers_409_with_its_reason_code(string code)
    {
        var (context, body) = await HandleRawAsync(new Reeve.Application.Workloads.WorkloadConsentRenewalRefusedException(code, "refused (test)"));

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("errorCode").GetString().Should().Be(code);
    }

    [Fact]
    public async Task A_capability_the_deployment_turned_off_answers_409_problem_json_with_its_code_capability_setting_and_reason()
    {
        var (context, body) = await HandleRawAsync(
            new CapabilitySwitchedOffException(CapabilitySwitches.CSharpScripting, "This workflow holds a C# script block and cannot be saved."));

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("errorCode").GetString().Should().Be("capability_switched_off");
        body.GetProperty("capability").GetString().Should().Be("csharp-scripting");
        body.GetProperty("setting").GetString().Should().Be("Managed:Capabilities:CSharpScripting");
        body.GetProperty("detail").GetString().Should().Contain("cannot be saved").And.Contain("Managed:Capabilities:CSharpScripting");
    }

    [Fact]
    public async Task An_interceptor_refusal_of_the_built_in_administrator_answers_409_with_its_code()
    {
        var (context, body) = await HandleRawAsync(
            new BuiltInAdministratorProtectedException(Guid.NewGuid(), "The built-in administrator cannot be disabled."));

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("errorCode").GetString().Should().Be("built_in_administrator");
        body.GetProperty("detail").GetString().Should().Be("The built-in administrator cannot be disabled.");
    }

    [Fact]
    public async Task A_version_number_race_answers_409_with_the_library_s_sentence()
    {
        var workflowId = Guid.NewGuid();
        var detail = $"Version '3' of workflow '{workflowId}' was written by somebody else first.";

        var (context, body) = await HandleRawAsync(new DuplicateResourceException(detail));

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("title", "status", "detail", "instance", "traceId");
        body.GetProperty("title").GetString().Should().Be("Conflict");
        body.GetProperty("detail").GetString().Should().Be(detail);
    }

    [Fact]
    public async Task TryHandleAsync_maps_CameraViewerLimitExceededException_to_429()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var httpContext = new DefaultHttpContext();
        var exception = new CameraViewerLimitExceededException(Guid.NewGuid());

        var handled = await handler.TryHandleAsync(httpContext, exception, CancellationToken.None);

        handled.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task TryHandleAsync_maps_ObjectStorageUnavailableException_to_503()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var httpContext = new DefaultHttpContext();

        var handled = await handler.TryHandleAsync(httpContext,
            new ObjectStorageUnavailableException("Object storage is temporarily unavailable.", new TimeoutException()),
            CancellationToken.None);

        handled.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task TryHandleAsync_keeps_the_Detail_of_a_workflow_library_UnauthorizedAccessException()
    {
        var problem = await HandleAsync(new WorkflowLibraryUnauthorizedAccessException("This workflow is not shared with you."));

        problem.Status.Should().Be(StatusCodes.Status403Forbidden);
        problem.Detail.Should().Be("This workflow is not shared with you.");
    }

    [Fact]
    public async Task TryHandleAsync_suppresses_the_Detail_of_a_BCL_UnauthorizedAccessException()
    {
        var problem = await HandleAsync(new UnauthorizedAccessException("Access to the path '/srv/reeve/keys' is denied."));

        problem.Status.Should().Be(StatusCodes.Status403Forbidden);
        problem.Detail.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(ForeignNamespaceExceptions))]
    public async Task TryHandleAsync_suppresses_the_Detail_of_a_namespace_that_merely_embeds_the_word(UnauthorizedAccessException exception)
    {
        var problem = await HandleAsync(exception);

        problem.Detail.Should().BeNull();
    }

    public static TheoryData<UnauthorizedAccessException> ForeignNamespaceExceptions() =>
    [
        new LookalikeUnauthorizedAccessException("Access to the path '/srv/reeve/keys' is denied."),
        new ThirdPartyUnauthorizedAccessException("Access to the path '/srv/reeve/keys' is denied."),
    ];

    [Fact]
    public void Every_first_party_root_namespace_the_api_ships_is_recognised_as_first_party()
    {
        var apiAssembly = typeof(DomainExceptionHandler).Assembly;
        var roots = apiAssembly.GetReferencedAssemblies()
            .Where(name => name.Name?.StartsWith("Reeve", StringComparison.Ordinal) == true)
            .Select(Assembly.Load)
            .Append(apiAssembly)
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => typeof(Exception).IsAssignableFrom(type))
            .Select(type => type.Namespace?.Split('.')[0])
            .OfType<string>()
            .Distinct()
            .ToList();

        roots.Should().HaveCountGreaterThan(1,
            "the corpus must span the workflow-library split or this gate cannot see the prefix it exists to guard");
        roots.Should().NotBeEmpty().And.OnlyContain(root => DomainExceptionHandler.IsFirstPartyNamespace(root));
    }

    [Fact]
    public async Task A_version_that_does_not_compile_answers_400_with_the_compilers_diagnostics()
    {
        var exception = new WorkflowDoesNotCompileException(
        [
            new CompilationDiagnostic("wire-port-unknown", "Port 'Out' is not declared.", "n1", "Out", [new CanvasPathSegment("loop", "Body")]),
            new CompilationDiagnostic("no-start-node", "The canvas has no start node."),
        ]);

        var (context, body) = await HandleRawAsync(exception);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("detail").GetString().Should().Be(exception.Message);
        var diagnostics = body.GetProperty("diagnostics").EnumerateArray().ToList();
        diagnostics.Select(d => d.GetProperty("ruleId").GetString()).Should().Equal("wire-port-unknown", "no-start-node");
        diagnostics[0].GetProperty("nodeId").GetString().Should().Be("n1");
        diagnostics[0].GetProperty("portName").GetString().Should().Be("Out");
        diagnostics[0].GetProperty("canvasPath")[0].GetProperty("branchName").GetString().Should().Be("Body");
        diagnostics[1].GetProperty("canvasPath").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_community_script_node_that_update_and_repair_cannot_approve_answers_403()
    {
        var (context, _) = await HandleRawAsync(new BlueprintCSharpScriptApprovalRequiredException(["script"]));

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task A_missing_script_approval_is_marked_and_names_the_script_nodes()
    {
        var (_, body) = await HandleRawAsync(new BlueprintCSharpScriptApprovalRequiredException(["chosen"]));

        body.GetProperty("errorCode").GetString().Should().Be("script_approval_required");
        body.GetProperty("scriptNodeIds")[0].GetString().Should().Be("chosen");
    }

    [Theory]
    [MemberData(nameof(StartRefusals))]
    public async Task Every_start_refusal_answers_the_status_the_debugger_route_documents(Exception refusal, int status)
    {
        var (context, _) = await HandleRawAsync(refusal);

        context.Response.StatusCode.Should().Be(status);
    }

    public static TheoryData<Exception, int> StartRefusals() => new()
    {
        { new WorkflowDoesNotCompileException([new CompilationDiagnostic("block-type-unknown", "no block")], Guid.NewGuid(), Guid.NewGuid()), StatusCodes.Status400BadRequest },
        { new WorkflowCompilationUnansweredException(Guid.NewGuid(), Guid.NewGuid(), new TimeoutException()), StatusCodes.Status503ServiceUnavailable },
        { new WorkflowValidationException("Workflow has no published version."), StatusCodes.Status400BadRequest },
        { new WorkflowScriptingPermissionException(), StatusCodes.Status403Forbidden },
        { new WorkflowNotFoundException(Guid.NewGuid()), StatusCodes.Status404NotFound },
        { new WorkflowConcurrencyException(Guid.NewGuid(), "Queued", "errored", "The queue is full."), StatusCodes.Status409Conflict },
        { new WorkflowStartRefusedException(Guid.NewGuid(), "workflow-disabled", "This workflow is disabled."), StatusCodes.Status403Forbidden },
        { new WorkflowStartRefusedException(Guid.NewGuid(), WorkflowStartRefusalCodes.AdmissionFaulted, "Whether this workflow may start could not be answered."), StatusCodes.Status503ServiceUnavailable },
        { StartFindings(), StatusCodes.Status400BadRequest },
    };

    private static WorkflowStartFindingsException StartFindings() => new(
        Guid.NewGuid(), Guid.NewGuid(), WorkflowFailureReasons.NodeValidationRefused,
        [
            new WorkflowValidationFinding("helper.type-changed", "The helper is no longer a Number.") { NodeId = "n1", Port = "Value" },
            new WorkflowValidationFinding("helper.retired", "The helper is gone."),
        ]);

    [Fact]
    public async Task A_start_whose_findings_refused_it_answers_400_with_them_as_diagnostics_as_the_librarys_execute_does()
    {
        var refusal = StartFindings();

        var (context, body) = await HandleRawAsync(refusal);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("detail").GetString().Should().Be(refusal.Message);
        var diagnostics = body.GetProperty(WorkflowStartFindingsException.ProblemExtension).EnumerateArray().ToList();
        diagnostics.Select(d => d.GetProperty("ruleId").GetString()).Should().Equal("helper.type-changed", "helper.retired");
        diagnostics[0].GetProperty("nodeId").GetString().Should().Be("n1");
        diagnostics[0].GetProperty("portName").GetString().Should().Be("Value");
        context.Response.Headers.RetryAfter.ToString().Should().BeEmpty("the same arguments are refused again");
    }

    [Fact]
    public async Task A_save_refused_with_a_code_answers_400_with_its_message_and_the_code()
    {
        var (context, body) = await HandleRawAsync(new WorkflowSaveRefusedException("The value was not sent back.", "secret-value-unmatched"));

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("detail").GetString().Should().Be("The value was not sent back.");
        body.GetProperty("code").GetString().Should().Be("secret-value-unmatched");
    }

    [Fact]
    public async Task A_start_the_host_refused_answers_403_with_its_message_and_code()
    {
        var refusal = new WorkflowStartRefusedException(Guid.NewGuid(), "workflow-disabled", "This workflow is disabled.");

        var (context, body) = await HandleRawAsync(refusal);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        body.GetProperty("detail").GetString().Should().Be("This workflow is disabled.");
        body.GetProperty(WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be("workflow-disabled");
        context.Response.Headers.RetryAfter.ToString().Should().BeEmpty("a refusal is not repeated by asking again");
    }

    [Fact]
    public async Task A_start_refused_because_scripting_is_switched_off_answers_409_with_the_capability_error_code()
    {
        var refusal = new WorkflowStartRefusedException(Guid.NewGuid(), "scripting-switched-off", "The deployment turned C# scripting off.");

        var (context, body) = await HandleRawAsync(refusal);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("errorCode").GetString().Should().Be("capability_switched_off");
        body.GetProperty("capability").GetString().Should().Be("csharp-scripting");
        body.GetProperty(WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be("scripting-switched-off");
    }

    [Fact]
    public async Task A_start_refused_because_no_plugin_provides_the_script_block_answers_409_with_its_code_and_the_plugin_named()
    {
        var detail = "Workflow 'x' holds a C# script block: the C# Script block is not available: install the csharp-script plugin from the plugin catalogue, or check that its pool is running.";
        var refusal = new WorkflowStartRefusedException(Guid.NewGuid(), "script-plugin-missing", detail);

        var (context, body) = await HandleRawAsync(refusal);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("detail").GetString().Should().Be(detail);
        body.GetProperty(WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be("script-plugin-missing");
        body.TryGetProperty("errorCode", out _).Should().BeFalse("the switch is on; only the plugin is missing");
    }

    [Fact]
    public async Task A_start_whose_admission_could_not_be_asked_answers_503_with_Retry_After_and_its_own_words()
    {
        var fault = new WorkflowStartRefusedException(
            Guid.NewGuid(), WorkflowStartRefusalCodes.AdmissionFaulted, "Whether this workflow may start could not be answered.",
            new TimeoutException($"flags store at {InternalHost}"));

        var (context, body) = await HandleRawAsync(fault);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().NotBeEmpty();
        body.GetProperty("detail").GetString().Should().Be("Whether this workflow may start could not be answered.");
        body.GetProperty(WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be(WorkflowStartRefusalCodes.AdmissionFaulted);
    }

    [Fact]
    public async Task A_workload_row_another_writer_moved_answers_409_not_the_500_net()
    {
        var lostRace = new WorkloadConcurrencyConflictException("Workload instance x was written by someone else.");

        var (context, _) = await HandleRawAsync(lostRace);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task A_workflow_another_write_moved_answers_409_with_the_librarys_reason()
    {
        var exception = new WorkflowDraftChangedException(Guid.NewGuid());

        var (context, body) = await HandleRawAsync(exception);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("detail").GetString().Should().Be(exception.Message);
    }

    [Fact]
    public async Task A_save_over_a_revision_another_write_moved_answers_409_with_the_revision_mismatch_code()
    {
        var exception = new WorkflowRevisionMismatchException(Guid.NewGuid(), 4);

        var (context, body) = await HandleRawAsync(exception);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("detail").GetString().Should().Be(exception.Message);
        body.GetProperty(WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be(WorkflowEditConflictCodes.RevisionMismatch);
    }

    [Fact]
    public async Task A_compile_that_could_not_answer_answers_503_with_Retry_After_and_its_own_words()
    {
        var exception = new WorkflowCompilationUnansweredException(
            Guid.NewGuid(), Guid.NewGuid(), "Whether it compiles could not be answered, so it was not made current.",
            new TimeoutException($"resolver timed out at {InternalHost}"));

        var (context, body) = await HandleRawAsync(exception);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().NotBeEmpty();
        body.GetProperty("detail").GetString().Should().Be(exception.Message);
    }

    [Fact]
    public async Task A_draft_analysis_fault_that_is_no_compile_fault_answers_503_with_Retry_After_and_without_the_faults_text()
    {
        var thrown = await Record.ExceptionAsync(() => Reeve.Api.Controllers.DraftAnalysisAnswer.AskAsync<int>(
            () => Task.FromException<int>(new InvalidOperationException($"store down at {InternalHost}")), Guid.NewGuid(), CancellationToken.None));

        thrown!.ToString().Should().Contain(InternalHost);

        var (context, body) = await HandleRawAsync(thrown);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().NotBeEmpty();
        body.GetProperty("detail").GetString().Should().NotBeNullOrEmpty().And.NotContain(InternalHost);
    }

    [Fact]
    public async Task A_raw_compilation_fault_answers_503_with_Retry_After_and_without_the_faults_text()
    {
        var exception = new CompilationFaultException(
            new CompilationDiagnostic("compilation-fault", $"resolver threw: connection to {InternalHost} refused"),
            new InvalidOperationException($"connection to {InternalHost} refused"));
        exception.ToString().Should().Contain(InternalHost);

        var (context, body) = await HandleRawAsync(exception);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().NotBeEmpty();
        body.GetProperty("detail").GetString().Should().NotBeNullOrEmpty().And.NotContain(InternalHost);
    }

    [Fact]
    public async Task A_save_whose_publish_could_not_finish_answers_503_naming_the_draft_it_stored()
    {
        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var workflow = new WorkflowResponse(workflowId, "Porch", null, null, "{}", null, null, false, null, null, null,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, versionId, DraftVersionNumber: 1);
        var exception = new WorkflowSaveNotPublishedException(
            new CreateWorkflowResponse(workflow, WorkflowSaveOutcome.PublishDeferred, versionId, 1, []), new TimeoutException($"store at {InternalHost}"));
        exception.ToString().Should().Contain(InternalHost);

        var (context, body) = await HandleRawAsync(exception);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().NotBeEmpty();
        body.GetProperty("detail").GetString().Should().Be(exception.Message).And.NotContain(InternalHost);
        body.GetProperty("workflow").GetProperty("id").GetGuid().Should().Be(workflowId);
        body.GetProperty("workflow").GetProperty("draftVersionId").GetGuid().Should().Be(versionId);
        body.GetProperty("versionId").GetGuid().Should().Be(versionId);
        body.GetProperty("versionNumber").GetInt32().Should().Be(1);
        body.GetProperty("outcome").GetString().Should().Be("PublishDeferred");
        body.GetProperty("diagnostics").GetArrayLength().Should().Be(0);
        body.GetProperty("versionPublished").GetBoolean().Should().BeFalse();
        body.GetProperty("publishDeferred").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_import_stored_while_its_publish_is_owed_still_names_the_secrets_it_left_out()
    {
        var versionId = Guid.NewGuid();
        var workflow = new WorkflowResponse(Guid.NewGuid(), "Porch", null, null, "{}", null, null, false, null, null, null,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, versionId, DraftVersionNumber: 1);
        var answer = new CreateWorkflowResponse(workflow, WorkflowSaveOutcome.PublishDeferred, versionId, 1, [])
        {
            DroppedSecrets = [new DroppedWorkflowSecretResponse("", "http1", "Headers", "Authorization", null, "masked")],
        };

        var (_, body) = await HandleRawAsync(new WorkflowSaveNotPublishedException(answer, new TimeoutException()));

        var dropped = body.GetProperty("droppedSecrets").EnumerateArray().Single();
        dropped.GetProperty("key").GetString().Should().Be("Authorization");
        dropped.GetProperty("reason").GetString().Should().Be("masked");
    }

    [Fact]
    public async Task A_publish_asked_inside_a_host_transaction_answers_500()
    {
        var (context, _) = await HandleRawAsync(new WorkflowPublishInHostTransactionException(Guid.NewGuid()));

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task An_unreadable_definition_answers_400_whose_detail_names_the_rule()
    {
        var exception = new InvalidWorkflowDefinitionException("the definition has no 'nodes' array");

        var problem = await HandleAsync(exception);

        problem.Status.Should().Be(StatusCodes.Status400BadRequest);
        problem.Detail.Should().Be(exception.Message);
    }

    [Fact]
    public async Task A_lost_optimistic_race_answers_409_with_the_generic_sentence()
    {
        var problem = await HandleAsync(new DbUpdateConcurrencyException("expected to affect 1 row(s), but actually affected 0"));

        problem.Status.Should().Be(StatusCodes.Status409Conflict);
        problem.Detail.Should().Be("The resource was modified by another request. Reload and try again.");
    }

    [Theory]
    [InlineData("ef10-save", "40001")]
    [InlineData("ef10-save", "40P01")]
    [InlineData("ef11-save", "40001")]
    [InlineData("ef11-save", "40P01")]
    [InlineData("ef11-query", "40P01")]
    public async Task A_serialization_failure_or_deadlock_answers_500_whatever_wraps_it(string shape, string sqlState)
    {
        var postgres = new PostgresException("deadlock detected", "ERROR", "ERROR", sqlState);
        Exception exception = shape switch
        {
            "ef10-save" => new InvalidOperationException(
                "An exception has been raised that is likely due to a transient failure.",
                new DbUpdateException("An error occurred while saving the entity changes.", postgres)),
            "ef11-save" => new DbUpdateConcurrencyException("An error occurred while saving the entity changes.", postgres),
            _ => postgres,
        };

        var problem = await HandleAsync(exception);

        problem.Status.Should().Be(StatusCodes.Status500InternalServerError);
        problem.Detail.Should().BeNull();
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("timeout")]
    [InlineData("shutdown")]
    [InlineData("save")]
    [InlineData("query")]
    public async Task A_database_that_does_not_answer_is_answered_with_503_and_a_retry_whatever_wraps_it(string shape)
    {
        var refused = new NpgsqlException($"Failed to connect to {InternalHost}", new SocketException((int)SocketError.ConnectionRefused));
        Exception exception = shape switch
        {
            "refused" => refused,
            "timeout" => new NpgsqlException("Exception while reading from stream", new TimeoutException()),
            "shutdown" => new PostgresException("terminating connection", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown),
            "save" => new DbUpdateException("An error occurred while saving the entity changes.", refused),
            _ => new InvalidOperationException("An exception has been raised that is likely due to a transient failure.", refused),
        };

        var (context, body) = await HandleRawAsync(exception);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("5");
        body.GetProperty("errorCode").GetString().Should().Be("database_unavailable");
        body.GetRawText().Should().NotContain(InternalHost);
    }

    [Fact]
    public async Task A_refusal_with_its_own_answer_keeps_it_when_a_database_outage_caused_it()
    {
        var (context, body) = await HandleRawAsync(new ObjectStorageUnavailableException(
            "The object storage is unavailable.", new NpgsqlException("Failed to connect", new TimeoutException())));

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        body.TryGetProperty("errorCode", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_database_error_that_is_no_outage_stays_500()
    {
        var problem = await HandleAsync(new PostgresException("relation does not exist", "ERROR", "ERROR", PostgresErrorCodes.UndefinedTable));

        problem.Status.Should().Be(StatusCodes.Status500InternalServerError);
    }

    public static TheoryData<string, bool> ConstraintViolations() => new()
    {
        { PostgresErrorCodes.UniqueViolation, false },
        { PostgresErrorCodes.UniqueViolation, true },
        { PostgresErrorCodes.ForeignKeyViolation, false },
        { PostgresErrorCodes.ForeignKeyViolation, true },
        { PostgresErrorCodes.RestrictViolation, true },
    };

    [Theory]
    [MemberData(nameof(ConstraintViolations))]
    public async Task A_constraint_violation_answers_409_without_naming_the_constraint(string sqlState, bool savedByEf)
    {
        const string constraint = "IX_qz_secret_constraint";
        Exception violation = new PostgresException(
            $"violates constraint \"{constraint}\"", "ERROR", "ERROR", sqlState, constraintName: constraint);
        if (savedByEf)
        {
            violation = new DbUpdateException("An error occurred while saving the entity changes.", violation);
        }

        var (context, body) = await HandleRawAsync(violation);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        body.GetRawText().Should().NotContain(constraint);
    }

    [Fact]
    public async Task A_unique_violation_and_a_foreign_key_violation_explain_themselves_differently()
    {
        var (_, unique) = await HandleRawAsync(new PostgresException("duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));
        var (_, foreignKey) = await HandleRawAsync(new PostgresException("referenced", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation));

        unique.GetProperty("detail").GetString().Should().Contain("already taken");
        foreignKey.GetProperty("detail").GetString().Should().Contain("does not exist").And.Contain("still in use");
    }

    [Fact]
    public async Task A_refusal_that_carries_a_unique_violation_keeps_its_own_status_and_sentence()
    {
        var inner = new PostgresException("duplicate", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);

        var (context, body) = await HandleRawAsync(new ArgumentException("A widget with that name already exists.", inner));

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        body.GetProperty("detail").GetString().Should().Be("A widget with that name already exists.");
    }

    [Fact]
    public async Task A_constraint_violation_is_logged_as_a_warning_naming_the_constraint()
    {
        var logger = new WarningCollectingLogger();
        var handler = new DomainExceptionHandler(logger);
        var httpContext = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        await handler.TryHandleAsync(
            httpContext,
            new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: "IX_qz_logged"),
            CancellationToken.None);

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("IX_qz_logged");
    }

    private sealed class WarningCollectingLogger : ILogger<DomainExceptionHandler>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private static async Task<(HttpContext Context, JsonElement Body)> HandleRawAsync(Exception exception)
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var httpContext = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        (await handler.TryHandleAsync(httpContext, exception, CancellationToken.None)).Should().BeTrue();

        httpContext.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(httpContext.Response.Body);
        return (httpContext, document.RootElement.Clone());
    }

    private static async Task<ProblemDetails> HandleAsync(Exception exception)
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var httpContext = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        var handled = await handler.TryHandleAsync(httpContext, exception, CancellationToken.None);
        handled.Should().BeTrue();

        httpContext.Response.Body.Position = 0;
        var problem = await JsonSerializer.DeserializeAsync<ProblemDetails>(
            httpContext.Response.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        return problem.Should().NotBeNull().And.Subject.As<ProblemDetails>();
    }
}

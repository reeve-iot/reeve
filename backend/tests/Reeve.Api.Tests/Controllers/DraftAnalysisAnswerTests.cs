using AwesomeAssertions;
using Reeve.Api.Controllers;
using Reeve.Application.Automations;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DraftAnalysisAnswerTests
{
    private const string InternalHost = "qz-store-host";

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(IOException))]
    public async Task A_fault_that_is_no_refusal_becomes_a_compile_that_could_not_answer_with_the_fault_inside(Type faultType)
    {
        var fault = (Exception)Activator.CreateInstance(faultType, $"store down at {InternalHost}")!;

        var thrown = await Record.ExceptionAsync(() => DraftAnalysisAnswer.AskAsync<int>(() => Task.FromException<int>(fault), Guid.NewGuid(), CancellationToken.None));

        thrown.Should().BeOfType<WorkflowCompilationUnansweredException>().Which.InnerException.Should().BeSameAs(fault);
        thrown!.Message.Should().NotContain(InternalHost, "the caller is told it may ask again, not what failed");
    }

    [Fact]
    public async Task A_cancellation_the_caller_asked_for_passes_through()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        var thrown = await Record.ExceptionAsync(() => DraftAnalysisAnswer.AskAsync<int>(
            () => Task.FromException<int>(new OperationCanceledException(source.Token)), null, source.Token));

        thrown.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task A_timeout_the_caller_did_not_ask_for_is_a_fault_to_retry()
    {
        var thrown = await Record.ExceptionAsync(() => DraftAnalysisAnswer.AskAsync<int>(
            () => Task.FromException<int>(new OperationCanceledException("resolver timed out")), null, CancellationToken.None));

        thrown.Should().BeOfType<WorkflowCompilationUnansweredException>();
    }

    [Fact]
    public async Task An_unknown_workflow_and_a_compile_fault_pass_through_for_the_handler_to_word()
    {
        var missing = new WorkflowNotFoundException(Guid.NewGuid());
        var compileFault = new CompilationFaultException(new CompilationDiagnostic("compilation-fault", "phase threw"), new InvalidOperationException());

        (await Record.ExceptionAsync(() => DraftAnalysisAnswer.AskAsync<int>(() => Task.FromException<int>(missing), null, CancellationToken.None)))
            .Should().BeSameAs(missing);
        (await Record.ExceptionAsync(() => DraftAnalysisAnswer.AskAsync<int>(() => Task.FromException<int>(compileFault), null, CancellationToken.None)))
            .Should().BeSameAs(compileFault);
    }

    [Fact]
    public async Task An_answer_is_returned_as_it_is()
    {
        (await DraftAnalysisAnswer.AskAsync(() => Task.FromResult(7), null, CancellationToken.None)).Should().Be(7);
    }
}

using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.ActionFlows;
using Reeve.Mobile.Core.ViewModels;
using static Reeve.Mobile.Tests.ActionFlowTestData;

namespace Reeve.Mobile.Tests;

public sealed class ActionFlowRunnerViewModelTests
{
    private const string Secret = "0E08SECRETDATASETTLV";

    private readonly FakeActionFlowApiClient api = new();
    private readonly ScriptedFulfiller fulfiller = new(Kind);
    private readonly ObservedClock clock = new();

    private ActionFlowRunnerViewModel Runner() => new(api, new ClientValueFulfillerRegistry([fulfiller]), clock);

    private void FlowStartsWith(ConfigFlowStepDto step) =>
        api.StartHandler = (_, _) => Task.FromResult(new ConfigFlowStartResponse("flow-1", step));

    private void SubmitsReturn(params ConfigFlowSubmitResponse[] responses)
    {
        var queue = new Queue<ConfigFlowSubmitResponse>(responses);
        api.SubmitHandler = (_, _, _) => Task.FromResult(queue.Dequeue());
    }

    [Fact]
    public async Task An_information_step_waits_for_Continue_then_submits_nothing_and_shows_the_result()
    {
        FlowStartsWith(Step("info", "InfoMessage", "Before we start", "Have the phone near the hub."));
        SubmitsReturn(Done(new Dictionary<string, object?> { ["network"] = JsonSerializer.SerializeToElement("Home") }));
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.Title.Should().Be("Before we start");
        vm.Message.Should().Be("Have the phone near the hub.");
        api.Submits.Should().BeEmpty("nothing is sent until the user continues");

        vm.ContinueCommand.Execute(null);
        await run;

        api.Submits.Should().ContainSingle().Which.Answers.Should().BeEmpty();
        vm.Phase.Should().Be(ActionFlowPhase.Done);
        vm.ResultLines.Should().Equal("network: Home");
        api.Aborts.Should().BeEmpty("a finished flow is already gone on the host");
    }

    private void SubmitsThrowThenReturn(Exception[] failures, ConfigFlowSubmitResponse? last = null)
    {
        var queue = new Queue<Exception>(failures);
        api.SubmitHandler = (_, _, _) => queue.TryDequeue(out var failure)
            ? throw failure
            : Task.FromResult(last ?? Done());
    }

    [Fact]
    public async Task A_refused_submit_returns_to_the_step_and_the_next_submit_is_the_ordinary_one()
    {
        FlowStartsWith(Step("info", "InfoMessage", "Confirm action", ""));
        SubmitsThrowThenReturn([new WriteRefusedException()]);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await WhenNoticeAsync(vm, ActionFlowRunnerViewModel.StepNotSubmitted);

        vm.Phase.Should().Be(ActionFlowPhase.Info);
        api.Aborts.Should().BeEmpty();
        await ContinueUntilSubmittedAsync(vm, api, 2);
        await run;

        vm.Phase.Should().Be(ActionFlowPhase.Done);
        api.Aborts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ConfigFlowErrorCodes.FlowOwnerBusy)]
    [InlineData(ConfigFlowErrorCodes.PluginTypeNotLoaded)]
    public async Task A_submit_the_host_could_not_run_yet_is_repeated_a_second_later_until_it_runs(string code)
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsThrowThenReturn([
            new ApiException((int)HttpStatusCode.ServiceUnavailable, "busy", code),
            new ApiException((int)HttpStatusCode.ServiceUnavailable, "busy", code)]);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await clock.WaitForTimersAsync(1);
        api.Submits.Should().HaveCount(1, "the retry waits a second");
        clock.Advance(TimeSpan.FromSeconds(1));
        await clock.WaitForTimersAsync(2);
        api.Submits.Should().HaveCount(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        await run;

        api.Submits.Should().HaveCount(3);
        vm.Phase.Should().Be(ActionFlowPhase.Done);
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_submit_the_host_keeps_refusing_as_busy_fails_after_the_retry_window()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        api.SubmitHandler = (_, _, _) => throw new ApiException(
            (int)HttpStatusCode.ServiceUnavailable, "busy", ConfigFlowErrorCodes.FlowOwnerBusy);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        for (var delays = 1; delays <= 249; delays++)
        {
            await clock.WaitForTimersAsync(delays);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        await run;

        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        vm.Message.Should().Be("busy");
        api.Submits.Count.Should().BeInRange(249, 251, "one attempt a second for the retry window");
    }

    [Fact]
    public async Task A_failure_with_another_code_is_not_retried()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        api.SubmitHandler = (_, _, _) => throw new ApiException((int)HttpStatusCode.ServiceUnavailable, "down", "SOMETHING_ELSE");
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await run;

        api.Submits.Should().ContainSingle();
        vm.Phase.Should().Be(ActionFlowPhase.Failed);
    }

    [Fact]
    public async Task A_refusal_then_an_unconfirmed_submit_is_done_and_leaving_sends_no_abort()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsThrowThenReturn([new WriteRefusedException(), new WriteUnconfirmedException()]);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await WhenNoticeAsync(vm, ActionFlowRunnerViewModel.StepNotSubmitted);
        await ContinueUntilSubmittedAsync(vm, api, 2);
        await run;
        await vm.LeaveAsync();

        vm.Phase.Should().Be(ActionFlowPhase.Done);
        api.Submits.Should().HaveCount(2);
        api.Aborts.Should().BeEmpty("the host accepted the step, and an abort would stop what it started");
    }

    [Fact]
    public async Task Leaving_after_an_unconfirmed_first_submit_sends_no_abort()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsThrowThenReturn([new WriteUnconfirmedException()]);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        await ContinueUntilSubmittedAsync(vm, api, 1);
        await run;
        await vm.LeaveAsync();

        vm.Phase.Should().Be(ActionFlowPhase.Done);
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_refusals_in_a_row_still_leave_a_way_to_submit_again()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsThrowThenReturn([new WriteRefusedException(), new WriteRefusedException()]);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        await ContinueUntilSubmittedAsync(vm, api, 3);
        await run;

        api.Submits.Should().HaveCount(3);

        vm.Phase.Should().Be(ActionFlowPhase.Done);
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_answer_after_a_refusal_is_classified_like_the_first()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsThrowThenReturn([new WriteRefusedException(), new ApiException((int)HttpStatusCode.Gone, "gone")]);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        await ContinueUntilSubmittedAsync(vm, api, 2);
        await run;

        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        vm.Message.Should().Be(ActionFlowRunnerViewModel.FlowExpired);
        api.Aborts.Should().BeEmpty("the host already dropped the flow");
    }

    [Fact]
    public async Task A_refused_client_value_is_asked_for_again_after_Try_again_not_held_and_resent()
    {
        FlowStartsWith(ClientValueStep());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Supplied(Secret));
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Supplied(Secret));
        SubmitsThrowThenReturn([new WriteRefusedException()]);
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Retryable);

        api.Submits.Should().ContainSingle();
        fulfiller.Requests.Should().ContainSingle("the value is not re-sent until the user asks");
        vm.TryAgainCommand.Execute(null);
        await run;

        fulfiller.Requests.Should().HaveCount(2);
        api.Submits.Should().HaveCount(2);
        vm.Phase.Should().Be(ActionFlowPhase.Done);
    }

    [Fact]
    public async Task A_start_that_is_refused_or_unconfirmed_fails_with_nothing_to_retry_or_abort()
    {
        foreach (Exception outcome in new Exception[] { new WriteRefusedException(), new WriteUnconfirmedException() })
        {
            api.StartHandler = (_, _) => throw outcome;
            var vm = Runner();

            await vm.RunAsync(Entry());
            await vm.LeaveAsync();

            vm.Phase.Should().Be(ActionFlowPhase.Failed);
            vm.ShowsTryAgain.Should().BeFalse();
        }

        api.Submits.Should().BeEmpty();
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_polling_step_resubmits_no_faster_than_the_host_interval_until_the_host_stops_polling()
    {
        FlowStartsWith(new ConfigFlowStepDto { Id = "wait", Title = "Waiting", Mode = "Polling", PollIntervalMs = 3000 });
        SubmitsReturn(
            new ConfigFlowSubmitResponse { Poll = true, PollIntervalMs = 5000, StepId = "wait" },
            Done());
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await clock.WaitForTimersAsync(1);
        clock.Advance(TimeSpan.FromMilliseconds(2900));
        api.Submits.Should().BeEmpty("the first poll waits the step's own interval");

        clock.Advance(TimeSpan.FromMilliseconds(100));
        await api.WaitForSubmitsAsync(1);
        await clock.WaitForTimersAsync(2);
        clock.Advance(TimeSpan.FromMilliseconds(4900));
        api.Submits.Should().HaveCount(1, "the host raised the interval to 5 s");

        clock.Advance(TimeSpan.FromMilliseconds(100));
        await run;

        api.Submits.Should().HaveCount(2);
        vm.Phase.Should().Be(ActionFlowPhase.Done);
    }

    [Fact]
    public async Task A_client_value_is_submitted_once_as_the_single_field_value_and_never_shown()
    {
        FlowStartsWith(ClientValueStep());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Supplied(Secret));
        SubmitsReturn(Done(new Dictionary<string, object?> { ["origin"] = "phone" }));
        var vm = Runner();

        await vm.RunAsync(Entry());

        var submit = api.Submits.Should().ContainSingle().Subject;
        submit.StepId.Should().Be("s1");
        submit.Answers.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("value", Secret));
        vm.Phase.Should().Be(ActionFlowPhase.Done);
        Shown(vm).Should().NotBeEmpty().And.OnlyContain(text => !text.Contains("SECRET"));
    }

    [Fact]
    public async Task The_fulfiller_is_given_the_step_kind_and_hints()
    {
        var hints = new Dictionary<string, string> { ["extendedPanIds"] = "AB" };
        FlowStartsWith(ClientValueStep(hints: hints));
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.NothingToOffer("nothing"));
        var vm = Runner();

        await vm.RunAsync(Entry());

        var request = fulfiller.Requests.Should().ContainSingle().Subject;
        request.Kind.Should().Be(Kind);
        request.Hints.Should().BeEquivalentTo(hints);
    }

    [Fact]
    public async Task Nothing_to_offer_ends_the_flow_with_the_reason_submits_nothing_and_aborts_it()
    {
        FlowStartsWith(ClientValueStep());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.NothingToOffer("Reeve sees A. This phone knows B."));
        var vm = Runner();

        await vm.RunAsync(Entry());

        vm.Phase.Should().Be(ActionFlowPhase.Blocked);
        vm.Message.Should().Be("Reeve sees A. This phone knows B.");
        api.Submits.Should().BeEmpty();
        api.Aborts.Should().Equal("flow-1");
    }

    [Fact]
    public async Task A_declined_value_offers_Try_again_and_a_second_attempt_can_succeed()
    {
        FlowStartsWith(ClientValueStep());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Declined());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Supplied(Secret));
        SubmitsReturn(Done());
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Retryable);
        api.Submits.Should().BeEmpty("a refusal submits nothing");
        fulfiller.Requests.Should().HaveCount(1, "a refused value is not re-asked unprompted");

        vm.TryAgainCommand.Execute(null);
        await run;

        fulfiller.Requests.Should().HaveCount(2);
        api.Submits.Should().ContainSingle();
        vm.Phase.Should().Be(ActionFlowPhase.Done);
    }

    [Fact]
    public async Task A_host_retry_on_a_client_value_shows_its_sentence_and_waits_before_asking_again()
    {
        FlowStartsWith(ClientValueStep());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Supplied(Secret));
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Supplied(Secret));
        SubmitsReturn(new ConfigFlowSubmitResponse { Retry = true, Message = "That network is not valid." }, Done());
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Retryable);
        vm.Message.Should().Be("That network is not valid.");
        api.Submits.Should().HaveCount(1);

        vm.TryAgainCommand.Execute(null);
        await run;

        api.Submits.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_client_value_kind_with_no_fulfiller_asks_for_an_update_submits_nothing_and_aborts()
    {
        FlowStartsWith(ClientValueStep(kind: "camera.qr-scan"));
        var vm = Runner();

        await vm.RunAsync(Entry());

        vm.Phase.Should().Be(ActionFlowPhase.Blocked);
        vm.Message.Should().Be(ActionFlowRunnerViewModel.UpdateTheApp);
        api.Submits.Should().BeEmpty();
        api.Aborts.Should().Equal("flow-1");
    }

    [Theory]
    [InlineData("Form")]
    [InlineData("OAuth2")]
    [InlineData("Validate")]
    public async Task A_step_mode_only_the_web_can_run_sends_the_user_to_the_web_UI_and_submits_nothing(string mode)
    {
        FlowStartsWith(Step("s", mode));
        var vm = Runner();

        await vm.RunAsync(Entry());

        vm.Phase.Should().Be(ActionFlowPhase.Blocked);
        vm.Message.Should().Be(ActionFlowRunnerViewModel.ContinueInWebUi);
        api.Submits.Should().BeEmpty();
        api.Aborts.Should().Equal("flow-1");
    }

    [Fact]
    public async Task A_step_mode_this_build_has_never_heard_of_asks_for_an_update_and_submits_nothing()
    {
        FlowStartsWith(Step("s", "HolographicProjection"));
        var vm = Runner();

        await vm.RunAsync(Entry());

        vm.Phase.Should().Be(ActionFlowPhase.Blocked);
        vm.Message.Should().Be(ActionFlowRunnerViewModel.UpdateTheApp);
        api.Submits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_later_step_this_phone_cannot_run_stops_the_flow_after_what_was_already_sent()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsReturn(new ConfigFlowSubmitResponse { Step = Step("form", "Form") });
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await run;

        api.Submits.Should().ContainSingle("only the information step was answered");
        vm.Phase.Should().Be(ActionFlowPhase.Blocked);
        api.Aborts.Should().Equal("flow-1");
    }

    [Fact]
    public async Task A_fatal_error_shows_the_hosts_sentence_and_does_not_abort_a_flow_the_host_already_ended()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsReturn(new ConfigFlowSubmitResponse { Error = true, Message = "The adapter said no." });
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await run;
        await vm.LeaveAsync();

        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        vm.Message.Should().Be("The adapter said no.");
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_retry_on_an_information_step_shows_the_sentence_and_waits_for_Continue_again()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        SubmitsReturn(new ConfigFlowSubmitResponse { Retry = true, Message = "Not yet." }, Done());
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await WhenNoticeAsync(vm, "Not yet.");

        vm.Phase.Should().Be(ActionFlowPhase.Info);
        await ContinueUntilSubmittedAsync(vm, api, 2);
        await run;

        vm.Phase.Should().Be(ActionFlowPhase.Done);
    }

    [Fact]
    public async Task Leaving_mid_flow_aborts_it_on_the_host_exactly_once()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);

        await vm.LeaveAsync();
        await vm.LeaveAsync();
        await run;

        api.Aborts.Should().Equal("flow-1");
        api.Submits.Should().BeEmpty();
    }

    [Fact]
    public async Task Leaving_while_the_fulfiller_is_being_asked_aborts_and_submits_nothing()
    {
        FlowStartsWith(ClientValueStep());
        var pending = new TaskCompletionSource<ClientValueOutcome>();
        var vm = new ActionFlowRunnerViewModel(
            api, new ClientValueFulfillerRegistry([new BlockingFulfiller(pending.Task)]), clock);

        var run = vm.RunAsync(Entry());
        await vm.LeaveAsync();
        pending.TrySetResult(ClientValueOutcome.Supplied(Secret));
        await run;

        api.Aborts.Should().Equal("flow-1");
        api.Submits.Should().BeEmpty();
    }

    [Fact]
    public async Task While_the_fulfiller_works_its_waiting_line_is_shown_and_gone_once_it_answers()
    {
        FlowStartsWith(ClientValueStep());
        var pending = new TaskCompletionSource<ClientValueOutcome>();
        var vm = new ActionFlowRunnerViewModel(
            api, new ClientValueFulfillerRegistry([new BlockingFulfiller(pending.Task, "Asking the phone.")]), clock);

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Working);
        vm.ShowsWaiting.Should().BeTrue();
        vm.WaitingMessage.Should().Be("Asking the phone.");

        pending.SetResult(ClientValueOutcome.Unavailable("Nothing."));
        await WhenAsync(vm, ActionFlowPhase.Retryable);
        vm.ShowsWaiting.Should().BeFalse();
        vm.WaitingMessage.Should().BeEmpty();
        await vm.LeaveAsync();
        await run;
    }

    [Fact]
    public async Task A_fulfiller_with_no_waiting_line_shows_none()
    {
        FlowStartsWith(ClientValueStep());
        var pending = new TaskCompletionSource<ClientValueOutcome>();
        var vm = new ActionFlowRunnerViewModel(
            api, new ClientValueFulfillerRegistry([new BlockingFulfiller(pending.Task)]), clock);

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Working);

        vm.ShowsWaiting.Should().BeFalse();
        await vm.LeaveAsync();
        pending.TrySetResult(ClientValueOutcome.Declined());
        await run;
    }

    [Fact]
    public async Task An_expired_flow_says_so_and_is_not_aborted()
    {
        FlowStartsWith(Step("info", "InfoMessage"));
        api.SubmitHandler = (_, _, _) => throw new ApiException((int)HttpStatusCode.Gone, "gone");
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Info);
        vm.ContinueCommand.Execute(null);
        await run;
        await vm.LeaveAsync();

        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        vm.Message.Should().Be(ActionFlowRunnerViewModel.FlowExpired);
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_value_submit_is_not_repeated_and_the_flow_is_aborted_on_leave()
    {
        FlowStartsWith(ClientValueStep());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Supplied(Secret));
        api.SubmitHandler = (_, _, _) => throw new ApiException(500, "boom");
        var vm = Runner();

        await vm.RunAsync(Entry());
        await vm.LeaveAsync();

        api.Submits.Should().ContainSingle("the value is sent once, never retried on its own");
        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        api.Aborts.Should().Equal("flow-1");
        Shown(vm).Should().NotBeEmpty().And.OnlyContain(text => !text.Contains("SECRET"));
    }

    [Fact]
    public async Task A_403_on_start_marks_the_run_forbidden_and_starts_no_flow()
    {
        api.StartHandler = (_, _) => throw new ApiException((int)HttpStatusCode.Forbidden, "no");
        var vm = Runner();

        await vm.RunAsync(Entry());

        vm.WasForbidden.Should().BeTrue();
        api.Submits.Should().BeEmpty();
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_failure_on_start_is_shown_and_does_not_mark_the_run_forbidden()
    {
        api.StartHandler = (_, _) => throw new ApiException(429, "Too many active flows.");
        var vm = Runner();

        await vm.RunAsync(Entry());

        vm.WasForbidden.Should().BeFalse();
        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        vm.Message.Should().Be("Too many active flows.");
    }

    [Fact]
    public async Task A_confirmation_the_user_declines_through_the_screen_submits_nothing()
    {
        FlowStartsWith(ClientValueStep());
        var vm = new ActionFlowRunnerViewModel(
            api, new ClientValueFulfillerRegistry([new AsksForConfirmation()]), clock);

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Confirming);
        vm.Title.Should().Be("Use Home?");
        vm.DeclineCommand.Execute(null);
        await WhenAsync(vm, ActionFlowPhase.Retryable);
        await vm.LeaveAsync();
        await run;

        api.Submits.Should().BeEmpty();
    }

    [Fact]
    public async Task Leaving_while_the_start_is_in_flight_aborts_the_flow_the_host_created()
    {
        var start = new TaskCompletionSource<ConfigFlowStartResponse>();
        api.StartHandler = (_, _) => start.Task;
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await vm.LeaveAsync();
        start.SetResult(new ConfigFlowStartResponse("flow-1", Step("info", "InfoMessage")));
        await run;

        api.Aborts.Should().Equal("flow-1");
        api.Submits.Should().BeEmpty();
    }

    [Theory]
    [InlineData(typeof(JsonException))]
    [InlineData(typeof(UriFormatException))]
    [InlineData(typeof(InvalidOperationException))]
    public async Task A_fault_outside_the_expected_types_ends_in_a_sentence_and_does_not_escape(Type fault)
    {
        FlowStartsWith(new ConfigFlowStepDto { Id = "p", Title = "t", Mode = "Polling", PollIntervalMs = 500 });
        api.SubmitHandler = (_, _, _) => throw (Exception)Activator.CreateInstance(fault, "<html>login</html>")!;
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await clock.WaitForTimersAsync(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        var act = async () => await run;

        await act.Should().NotThrowAsync();
        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        vm.Message.Should().Be(ActionFlowRunnerViewModel.Unreachable, "the fault's own text is not shown");
        api.Aborts.Should().Equal(["flow-1"], "the host flow is dropped");
    }

    [Fact]
    public async Task A_fulfiller_that_throws_fails_the_flow_and_drops_it_on_the_host()
    {
        FlowStartsWith(ClientValueStep());
        var vm = new ActionFlowRunnerViewModel(
            api, new ClientValueFulfillerRegistry([new ThrowingFulfiller()]), clock);

        var act = async () => await vm.RunAsync(Entry());

        await act.Should().NotThrowAsync();
        vm.Phase.Should().Be(ActionFlowPhase.Failed);
        api.Aborts.Should().Equal("flow-1");
    }

    [Fact]
    public async Task A_declined_value_says_nothing_was_sent()
    {
        FlowStartsWith(ClientValueStep());
        fulfiller.Outcomes.Enqueue(ClientValueOutcome.Declined());
        var vm = Runner();

        var run = vm.RunAsync(Entry());
        await WhenAsync(vm, ActionFlowPhase.Retryable);

        vm.Message.Should().Be(ActionFlowRunnerViewModel.NothingWasSent);
        await vm.LeaveAsync();
        await run;
    }

    private static IEnumerable<string> Shown(ActionFlowRunnerViewModel vm) =>
        new[] { vm.Title, vm.Message, vm.Notice, vm.AcceptText, vm.CancelText }
            .Concat(vm.ResultLines)
            .Concat(vm.Choices.SelectMany(choice => new[] { choice.Title, choice.Detail }));

    private sealed class BlockingFulfiller(Task<ClientValueOutcome> outcome, string? waiting = null) : IClientValueFulfiller
    {
        public string Kind => ActionFlowTestData.Kind;

        public string? WaitingText => waiting;

        public Task<ClientValueOutcome> FulfilAsync(ClientValueRequest request, IClientValueChooser chooser, CancellationToken ct) => outcome;
    }

    private sealed class AsksForConfirmation : IClientValueFulfiller
    {
        public string Kind => ActionFlowTestData.Kind;

        public string? WaitingText => null;

        public async Task<ClientValueOutcome> FulfilAsync(ClientValueRequest request, IClientValueChooser chooser, CancellationToken ct) =>
            await chooser.ConfirmAsync("Use Home?", "Home", "Use it", "Cancel", ct)
                ? ClientValueOutcome.Supplied(Secret)
                : ClientValueOutcome.Declined();
    }

    private sealed class ThrowingFulfiller : IClientValueFulfiller
    {
        public string Kind => ActionFlowTestData.Kind;

        public string? WaitingText => null;

        public Task<ClientValueOutcome> FulfilAsync(ClientValueRequest request, IClientValueChooser chooser, CancellationToken ct) =>
            throw new InvalidOperationException("platform fault");
    }
}

using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.ActionFlows;
using Reeve.Mobile.Core.ViewModels;
using static Reeve.Mobile.Tests.ActionFlowTestData;

namespace Reeve.Mobile.Tests;

public sealed class IntegrationActionsViewModelTests
{
    private readonly FakeActionFlowApiClient api = new();

    private readonly FakeNavigator navigator = new();

    private IntegrationActionsViewModel Sut() =>
        new(api, new ClientValueFulfillerRegistry([new ScriptedFulfiller(Kind)]), navigator, new FakeTimeProvider());

    [Fact]
    public async Task Loading_lists_the_flows_this_phone_can_run()
    {
        api.InstancesHandler = () => Task.FromResult<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>(
        [
            Instance("Matter", true, Flow("phone", "Use this phone", Kind), Flow("code", "Sharing code", null)),
        ]);
        var vm = Sut();

        await vm.LoadAsync();

        vm.Phase.Should().Be(IntegrationActionsPhase.Listed);
        vm.Entries.Should().ContainSingle().Which.ActionId.Should().Be("phone");
    }

    [Fact]
    public async Task A_403_on_the_list_hides_every_entry()
    {
        api.InstancesHandler = () => throw new ApiException((int)HttpStatusCode.Forbidden, "no");
        var vm = Sut();

        await vm.LoadAsync();

        vm.Phase.Should().Be(IntegrationActionsPhase.NotPermitted);
        vm.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unreachable_host_is_unavailable_not_empty()
    {
        api.InstancesHandler = () => throw new HttpRequestException("offline");
        var vm = Sut();

        await vm.LoadAsync();

        vm.Phase.Should().Be(IntegrationActionsPhase.Unavailable);
    }

    [Fact]
    public async Task A_403_on_start_hides_the_entries_and_closes_the_runner()
    {
        api.InstancesHandler = () => Task.FromResult<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>(
            [Instance("Matter", true, Flow("phone", "Use this phone", Kind))]);
        api.StartHandler = (_, _) => throw new ApiException((int)HttpStatusCode.Forbidden, "no");
        var vm = Sut();
        await vm.LoadAsync();

        await vm.RunAsync(vm.Entries.Single());

        vm.Phase.Should().Be(IntegrationActionsPhase.NotPermitted);
        vm.Entries.Should().BeEmpty();
        vm.Runner.Should().BeNull();
    }

    [Fact]
    public async Task Closing_a_running_flow_aborts_it_and_returns_to_the_list()
    {
        api.InstancesHandler = () => Task.FromResult<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>(
            [Instance("Matter", true, Flow("phone", "Use this phone", Kind))]);
        api.StartHandler = (_, _) => Task.FromResult(new Reeve.Contracts.ConfigFlowStartResponse("flow-9", Step("info", "InfoMessage")));
        var vm = Sut();
        await vm.LoadAsync();

        var run = vm.RunAsync(vm.Entries.Single());
        await WhenAsync(vm.Runner!, ActionFlowPhase.Info);
        vm.ShowsRunner.Should().BeTrue();

        await vm.CloseRunnerAsync();
        await run;

        api.Aborts.Should().Equal("flow-9");
        vm.Phase.Should().Be(IntegrationActionsPhase.Listed);
        vm.Runner.Should().BeNull();
        api.Starts.Should().ContainSingle().Which.ActionId.Should().Be("phone");
    }

    [Fact]
    public async Task Returning_from_a_flow_reads_the_list_again_so_a_finished_flow_is_no_longer_offered()
    {
        var offered = true;
        api.InstancesHandler = () => Task.FromResult<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>(
            offered ? [Instance("Matter", true, Flow("phone", "Use this phone", Kind))] : []);
        api.StartHandler = (_, _) => Task.FromResult(new Reeve.Contracts.ConfigFlowStartResponse("flow-9", Step("info", "InfoMessage")));
        var vm = Sut();
        await vm.LoadAsync();
        var run = vm.RunAsync(vm.Entries.Single());
        await WhenAsync(vm.Runner!, ActionFlowPhase.Info);

        offered = false;
        await vm.CloseRunnerAsync();
        await run;

        vm.Phase.Should().Be(IntegrationActionsPhase.Listed);
        vm.Entries.Should().BeEmpty();
        vm.StatusText.Should().Be(IntegrationActionsViewModel.EmptyText);
    }

    [Fact]
    public async Task Entries_stay_disabled_while_the_list_is_read_again_and_a_tap_on_one_starts_nothing()
    {
        var read = new TaskCompletionSource<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>();
        api.InstancesHandler = () => Task.FromResult<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>(
            [Instance("Matter", true, Flow("phone", "Use this phone", Kind))]);
        var started = 0;
        api.StartHandler = (_, _) =>
        {
            started++;
            return Task.FromResult(new Reeve.Contracts.ConfigFlowStartResponse("flow-9", Step("info", "InfoMessage")));
        };
        var vm = Sut();
        await vm.LoadAsync();
        var entry = vm.Entries.Single();
        api.InstancesHandler = () => read.Task;

        var reload = vm.LoadAsync();
        vm.Entries.Should().ContainSingle("the old list stays visible until the answer lands");
        vm.EntriesEnabled.Should().BeFalse();
        await vm.RunAsync(entry);
        vm.Phase.Should().Be(IntegrationActionsPhase.Loading);
        vm.Runner.Should().BeNull();
        started.Should().Be(0);

        read.SetResult([Instance("Matter", true)]);
        await reload;

        vm.Phase.Should().Be(IntegrationActionsPhase.Listed);
        vm.Entries.Should().BeEmpty("the host no longer offers the action");
        vm.EntriesEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_reload_drops_the_stale_entries()
    {
        api.InstancesHandler = () => Task.FromResult<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>(
            [Instance("Matter", true, Flow("phone", "Use this phone", Kind))]);
        var vm = Sut();
        await vm.LoadAsync();
        api.InstancesHandler = () => throw new HttpRequestException("offline");

        await vm.LoadAsync();

        vm.Phase.Should().Be(IntegrationActionsPhase.Unavailable);
        vm.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Leaving_aborts_an_open_flow_and_goes_back()
    {
        api.InstancesHandler = () => Task.FromResult<IReadOnlyList<Reeve.Contracts.PluginInstanceResponse>>(
            [Instance("Matter", true, Flow("phone", "Use this phone", Kind))]);
        api.StartHandler = (_, _) => Task.FromResult(new Reeve.Contracts.ConfigFlowStartResponse("flow-3", Step("info", "InfoMessage")));
        var vm = Sut();
        await vm.LoadAsync();
        var run = vm.RunAsync(vm.Entries.Single());
        await WhenAsync(vm.Runner!, ActionFlowPhase.Info);

        await vm.LeaveAsync();
        await run;

        api.Aborts.Should().Equal("flow-3");
        navigator.LastRoute.Should().Be("back");
    }

    [Fact]
    public async Task An_empty_list_says_so_instead_of_showing_nothing()
    {
        var vm = Sut();

        await vm.LoadAsync();

        vm.StatusText.Should().Be(IntegrationActionsViewModel.EmptyText);
        vm.ShowsStatus.Should().BeTrue();
    }

    [Fact]
    public async Task Two_taps_on_an_entry_start_one_flow()
    {
        var start = new TaskCompletionSource<Reeve.Contracts.ConfigFlowStartResponse>();
        api.StartHandler = (_, _) => start.Task;
        var vm = Sut();

        vm.RunCommand.Execute(Entry());
        vm.RunCommand.Execute(Entry());

        api.Starts.Should().HaveCount(1);
        await vm.CloseRunnerAsync();
    }

    [Fact]
    public async Task Reloading_while_a_flow_runs_keeps_the_runner_on_screen()
    {
        api.StartHandler = (_, _) => Task.FromResult(new Reeve.Contracts.ConfigFlowStartResponse("flow-1", Step("info", "InfoMessage")));
        var vm = Sut();

        _ = vm.RunAsync(Entry());
        await vm.LoadAsync();

        vm.ShowsRunner.Should().BeTrue();
        vm.Phase.Should().Be(IntegrationActionsPhase.Running);
        await vm.CloseRunnerAsync();
    }

    [Fact]
    public async Task A_body_the_host_never_sends_makes_the_list_unavailable_instead_of_throwing()
    {
        api.InstancesHandler = () => throw new System.Text.Json.JsonException("<html>");
        var vm = Sut();

        var act = async () => await vm.LoadAsync();

        await act.Should().NotThrowAsync();
        vm.Phase.Should().Be(IntegrationActionsPhase.Unavailable);
    }

    [Fact]
    public async Task The_page_disappearing_aborts_the_flow()
    {
        var vm = await RunningInfoFlowAsync(new PromptingFulfiller { Showing = false });

        await vm.DeactivateAsync();

        api.Aborts.Should().Equal("flow-1");
        vm.Phase.Should().Be(IntegrationActionsPhase.Listed);
    }

    [Fact]
    public async Task The_page_disappearing_under_a_consent_screen_keeps_the_flow_and_still_delivers_its_answer()
    {
        var consent = new TaskCompletionSource<ClientValueOutcome>();
        var prompting = new PromptingFulfiller { Showing = true, Outcome = consent.Task };
        api.StartHandler = (_, _) => Task.FromResult(new Reeve.Contracts.ConfigFlowStartResponse("flow-1", ClientValueStep()));
        api.SubmitHandler = (_, _, _) => Task.FromResult(Done());
        var vm = new IntegrationActionsViewModel(api, new ClientValueFulfillerRegistry([prompting]), navigator, new FakeTimeProvider());

        var run = vm.RunAsync(Entry());
        await vm.DeactivateAsync();
        vm.ShowsRunner.Should().BeTrue();
        api.Aborts.Should().BeEmpty("the OS covering the page is not the user leaving");

        await vm.LoadAsync();
        vm.ShowsRunner.Should().BeTrue("the page coming back does not hide the running flow");

        prompting.Showing = false;
        consent.SetResult(ClientValueOutcome.Supplied("SECRETTLV"));
        await run;

        api.Submits.Should().ContainSingle().Which.Answers["value"].Should().Be("SECRETTLV");
        vm.Runner!.Phase.Should().Be(ActionFlowPhase.Done);
        api.Aborts.Should().BeEmpty();
    }

    [Fact]
    public async Task An_explicit_leave_aborts_even_while_a_consent_screen_is_up()
    {
        var vm = await RunningInfoFlowAsync(new PromptingFulfiller { Showing = true });

        await vm.LeaveAsync();

        api.Aborts.Should().Equal("flow-1");
        navigator.LastRoute.Should().Be("back");
    }

    private async Task<IntegrationActionsViewModel> RunningInfoFlowAsync(PromptingFulfiller fulfiller)
    {
        api.StartHandler = (_, _) => Task.FromResult(new Reeve.Contracts.ConfigFlowStartResponse("flow-1", Step("info", "InfoMessage")));
        var vm = new IntegrationActionsViewModel(api, new ClientValueFulfillerRegistry([fulfiller]), navigator, new FakeTimeProvider());
        _ = vm.RunAsync(Entry());
        await WhenAsync(vm.Runner!, ActionFlowPhase.Info);
        return vm;
    }

    private sealed class PromptingFulfiller : IClientValueFulfiller, IPlatformPromptSource
    {
        public string Kind => ActionFlowTestData.Kind;

        public string? WaitingText => null;

        public bool Showing { get; set; }

        public Task<ClientValueOutcome> Outcome { get; set; } = Task.FromResult(ClientValueOutcome.Declined());

        public bool IsPromptShowing => Showing;

        public Task<ClientValueOutcome> FulfilAsync(ClientValueRequest request, IClientValueChooser chooser, CancellationToken ct) => Outcome;
    }
}

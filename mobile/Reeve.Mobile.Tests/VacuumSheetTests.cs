using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class VacuumSheetTests
{
    private const string Areas = "vacuum.selectedAreas";
    private static readonly string[] AllVerbs = ["start", "pause", "stop", "return_to_base", "locate"];

    private sealed record Build(
        string? Activity = "docked",
        double? Battery = 100,
        string[]? Offered = null,
        string[]? Selected = null,
        string[]? Verbs = null,
        string[]? Speeds = null,
        string? Speed = null,
        string? Current = null,
        bool CommandControllable = true,
        bool AreasControllable = true,
        bool AreasCritical = false,
        bool DeclareBattery = true,
        bool DeclareActivity = true,
        bool Extra = false,
        string SpeedLabel = "Suction",
        string[]? Semantics = null);

    private static (CapabilityAvailabilityDescriptor Descriptor, Dictionary<string, CanonicalCapabilityStateValue?> State) Make(Build b)
    {
        var capabilities = new List<CapabilityAvailability>();
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        if (b.DeclareActivity)
        {
            capabilities.Add(new("vacuum.activity", CapabilityKind.Enum, false, "Activity", AllowedTokens: ["cleaning", "docked", "idle", "paused", "returning", "error"]));
            if (b.Activity is not null)
            {
                state["vacuum.activity"] = new(CapabilityKind.Enum, Text: b.Activity);
            }
        }

        if (b.Verbs is not null)
        {
            capabilities.Add(new("vacuum.command", CapabilityKind.Enum, b.CommandControllable, "Command", AllowedTokens: b.Verbs));
        }

        if (b.DeclareBattery)
        {
            capabilities.Add(new("vacuum.batteryLevel", CapabilityKind.Number, false, "Battery level", Unit: "percent", Min: 0, Max: 100));
            if (b.Battery is double level)
            {
                state["vacuum.batteryLevel"] = new(CapabilityKind.Number, Number: level);
            }
        }

        if (b.Offered is not null)
        {
            capabilities.Add(new(Areas, CapabilityKind.TokenSet, b.AreasControllable, "Selected areas", AllowedTokens: b.Offered, IsCritical: b.AreasCritical));
            if (b.Selected is not null)
            {
                state[Areas] = new(CapabilityKind.TokenSet) { Tokens = b.Selected };
            }
        }

        if (b.Current is not null)
        {
            capabilities.Add(new("vacuum.currentArea", CapabilityKind.OpenEnum, false, "Current area", AllowedTokens: b.Offered));
            state["vacuum.currentArea"] = new(CapabilityKind.OpenEnum, Text: b.Current);
        }

        if (b.Speeds is not null)
        {
            capabilities.Add(new("vacuum.fanSpeed", CapabilityKind.OpenEnum, true, b.SpeedLabel, AllowedTokens: b.Speeds)
            {
                Options = b.Semantics?.Select(meaning => new CapabilityOption(b.Speeds[0], Semantics: [meaning])).ToArray(),
            });
            if (b.Speed is not null)
            {
                state["vacuum.fanSpeed"] = new(CapabilityKind.OpenEnum, Text: b.Speed);
            }
        }

        if (b.Extra)
        {
            capabilities.Add(new("vacuum.dustBin", CapabilityKind.Number, false, "Dust bin", Unit: "percent"));
            state["vacuum.dustBin"] = new(CapabilityKind.Number, Number: 61);
        }

        return (new CapabilityAvailabilityDescriptor(DeviceType.Vacuum, capabilities), state);
    }

    private static VacuumSheet Sheet(Build b, bool canControl = true, bool unreachable = false, ViewMode mode = ViewMode.Basic, IReadOnlyDictionary<string, string>? labels = null)
    {
        var (descriptor, state) = Make(b);
        return VacuumSheet.From(descriptor, state, AreaNaming.From(descriptor, labels), canControl, unreachable, mode);
    }

    private static Dictionary<string, string> Labels(params (string Area, string Label)[] pairs) =>
        pairs.ToDictionary(pair => pair.Area, pair => pair.Label);

    [Fact]
    public void Status_and_battery_read_from_what_the_device_declares()
    {
        var sheet = Sheet(new Build(Activity: "cleaning", Battery: 64));

        sheet.StatusText.Should().Be("Cleaning");
        sheet.BatteryText.Should().Be($"Battery 64{CanonicalValueFormatter.SymbolSpace}%");
        sheet.BatteryLow.Should().BeFalse();
    }

    [Fact]
    public void A_vacuum_that_declares_no_battery_shows_none()
    {
        Sheet(new Build(DeclareBattery: false)).BatteryText.Should().BeNull();
    }

    [Fact]
    public void A_battery_the_device_has_not_reported_shows_nothing_rather_than_zero()
    {
        Sheet(new Build(Battery: null)).BatteryText.Should().BeNull();
    }

    [Fact]
    public void A_low_battery_is_flagged()
    {
        Sheet(new Build(Battery: 15)).BatteryLow.Should().BeTrue();
    }

    [Fact]
    public void A_device_out_of_reach_reads_Offline_with_no_stale_battery_or_room()
    {
        var sheet = Sheet(new Build(Activity: "cleaning", Battery: 40, Offered: ["Kitchen"], Current: "Kitchen"), unreachable: true);

        sheet.StatusText.Should().Be("Offline");
        sheet.BatteryText.Should().BeNull();
        sheet.CurrentAreaText.Should().BeNull();
    }

    [Fact]
    public void An_error_is_marked_as_one_and_keeps_its_words()
    {
        var sheet = Sheet(new Build(Activity: "error"));

        sheet.IsError.Should().BeTrue();
        sheet.StatusText.Should().Be("Error");
    }

    [Fact]
    public void Without_a_reported_activity_the_hero_does_not_invent_one()
    {
        Sheet(new Build(Activity: null)).StatusText.Should().Be("Status unknown");
        Sheet(new Build(DeclareActivity: false)).StatusText.Should().Be("Status unknown");
    }

    [Fact]
    public void A_device_that_is_no_vacuum_gets_an_empty_sheet()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, [new("light.isOn", CapabilityKind.Toggle, true, "Power")]);

        VacuumSheet.From(descriptor, null, AreaNaming.Unlabelled, true, false, ViewMode.Basic).Should().BeSameAs(VacuumSheet.None);
        VacuumSheet.From(null, null, AreaNaming.Unlabelled, true, false, ViewMode.Basic).Should().BeSameAs(VacuumSheet.None);
    }

    [Fact]
    public void A_vacuum_with_no_areas_has_no_area_section_and_a_plain_Clean_button()
    {
        var sheet = Sheet(new Build(Verbs: AllVerbs));

        sheet.HasAreas.Should().BeFalse();
        sheet.AreasSelectable.Should().BeFalse();
        VacuumCopy.CleanText(sheet.AreasSelectable, 0).Should().Be("Clean");
    }

    [Fact]
    public void Areas_are_named_by_the_administrators_labels_and_fall_back_to_Unnamed_area()
    {
        var sheet = Sheet(
            new Build(Verbs: AllVerbs, Offered: ["Kitchen", "11001", "11002"], Selected: ["11001"]),
            labels: Labels(("Kitchen", "Kuchnia"), ("11001", "Salon")));

        sheet.Areas.Select(area => area.Name).Should().Equal("Kuchnia", "Salon", "Unnamed area 2");
        sheet.Areas.Select(area => area.IsUnnamed).Should().Equal(false, false, true);
        sheet.Areas.Select(area => area.Token).Should().Equal("Kitchen", "11001", "11002");
        sheet.ReportedAreas.Should().Equal("11001");
    }

    [Fact]
    public void A_single_unnamed_area_reads_Unnamed_area_without_a_number()
    {
        Sheet(new Build(Verbs: AllVerbs, Offered: ["11001"])).Areas.Single().Name.Should().Be("Unnamed area");
    }

    [Fact]
    public void Many_areas_are_all_offered()
    {
        var offered = Enumerable.Range(1, 14).Select(number => $"Room {number}").ToArray();

        Sheet(new Build(Verbs: AllVerbs, Offered: offered)).Areas.Should().HaveCount(14);
    }

    [Fact]
    public void Areas_the_device_does_not_offer_are_not_shown_as_selected()
    {
        Sheet(new Build(Verbs: AllVerbs, Offered: ["Kitchen"], Selected: ["Kitchen", "Gone"])).ReportedAreas.Should().Equal("Kitchen");
    }

    [Theory]
    [InlineData(0, "Clean everywhere")]
    [InlineData(1, "Clean 1 area")]
    [InlineData(2, "Clean 2 areas")]
    public void The_primary_button_counts_the_chosen_areas(int selected, string expected)
    {
        VacuumCopy.CleanText(areasSelectable: true, selected).Should().Be(expected);
    }

    [Fact]
    public void Areas_the_account_cannot_change_show_what_the_device_reports_and_the_button_stays_plain()
    {
        var viewOnly = Sheet(new Build(Verbs: AllVerbs, Offered: ["Kitchen"], Selected: ["Kitchen"]), canControl: false);
        var readOnly = Sheet(new Build(Verbs: AllVerbs, Offered: ["Kitchen"], Selected: ["Kitchen"], AreasControllable: false));
        var critical = Sheet(new Build(Verbs: AllVerbs, Offered: ["Kitchen"], Selected: ["Kitchen"], AreasCritical: true));

        foreach (var sheet in new[] { viewOnly, readOnly, critical })
        {
            sheet.HasAreas.Should().BeTrue();
            sheet.AreasSelectable.Should().BeFalse();
            sheet.ReportedAreas.Should().Equal("Kitchen");
        }
    }

    [Fact]
    public void Areas_cannot_be_chosen_on_a_device_with_no_start_command()
    {
        Sheet(new Build(Verbs: ["locate"], Offered: ["Kitchen"])).AreasSelectable.Should().BeFalse();
    }

    [Fact]
    public void Only_the_verbs_the_device_declares_show()
    {
        var sheet = Sheet(new Build(Verbs: ["start", "locate", "stop"]));

        sheet.Shows("start").Should().BeTrue();
        sheet.Shows("locate").Should().BeTrue();
        sheet.Shows("stop").Should().BeTrue();
        sheet.Shows("pause").Should().BeFalse();
        sheet.Shows("return_to_base").Should().BeFalse();
    }

    [Fact]
    public void Stop_shows_when_declared_and_is_absent_when_not()
    {
        Open(new Sender(), new Build(Verbs: ["start", "pause", "stop", "locate"])).ShowStop.Should().BeTrue();
        var without = Open(new Sender(), new Build(Verbs: ["start", "pause", "locate"]));

        without.ShowStop.Should().BeFalse();
        without.HasSecondary.Should().BeTrue();
    }

    [Fact]
    public void The_secondary_row_has_no_place_when_none_of_its_verbs_is_declared()
    {
        Open(new Sender(), new Build(Verbs: ["start"])).HasSecondary.Should().BeFalse();
        Open(new Sender(), new Build(Verbs: ["stop"])).HasSecondary.Should().BeTrue();
    }

    [Fact]
    public void A_device_with_no_command_capability_has_no_buttons()
    {
        var sheet = Sheet(new Build());

        sheet.Verbs.Should().BeEmpty();
        sheet.CanAct.Should().BeFalse();
    }

    [Fact]
    public void A_command_capability_the_device_marks_read_only_has_no_buttons()
    {
        Sheet(new Build(Verbs: AllVerbs, CommandControllable: false)).Verbs.Should().BeEmpty();
    }

    [Fact]
    public void A_view_only_account_sees_the_buttons_but_none_is_enabled()
    {
        var sheet = Sheet(new Build(Verbs: AllVerbs, Activity: "cleaning"), canControl: false);

        sheet.Shows("start").Should().BeTrue();
        foreach (var verb in AllVerbs)
        {
            sheet.IsEnabled(verb).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("docked", false, false)]
    [InlineData("cleaning", true, true)]
    [InlineData("paused", false, true)]
    [InlineData("returning", true, true)]
    [InlineData("idle", false, false)]
    [InlineData("error", false, false)]
    public void Pause_and_stop_follow_what_the_vacuum_is_doing_and_return_to_base_is_always_open(string activity, bool pause, bool stop)
    {
        var sheet = Sheet(new Build(Verbs: AllVerbs, Activity: activity));

        sheet.IsEnabled("pause").Should().Be(pause);
        sheet.IsEnabled("stop").Should().Be(stop);
        sheet.IsEnabled("return_to_base").Should().BeTrue();
        sheet.IsEnabled("start").Should().BeTrue();
        sheet.IsEnabled("locate").Should().BeTrue();
    }

    [Fact]
    public void The_clean_mode_shows_with_its_options_when_declared_and_marks_the_reported_one()
    {
        var sheet = Sheet(new Build(Speeds: ["quiet", "Standard", "turbo"], Speed: "Standard"));

        sheet.ChoiceLabel.Should().Be("Suction");
        sheet.Choices.Select(choice => choice.Display).Should().Equal("Quiet", "Standard", "Turbo");
        sheet.Choices.Where(choice => choice.IsSelected).Select(choice => choice.Token).Should().Equal("Standard");
        sheet.CanChoose.Should().BeTrue();
    }

    [Theory]
    [InlineData("Fan speed", "vacuum_then_mop", "Cleaning mode")]
    [InlineData("Fan speed", "deep_clean", "Cleaning mode")]
    [InlineData("Fan speed", "quiet", "Fan speed")]
    [InlineData("Fan speed", null, "Fan speed")]
    [InlineData("Suction", "mop", "Suction")]
    public void The_clean_mode_is_titled_as_the_web_titles_it(string declaredLabel, string? semantics, string expected)
    {
        var sheet = Sheet(new Build(Speeds: ["a", "b"], SpeedLabel: declaredLabel, Semantics: semantics is null ? null : [semantics]));

        sheet.ChoiceLabel.Should().Be(expected);
    }

    [Fact]
    public void A_vacuum_without_a_clean_mode_shows_no_such_control()
    {
        Sheet(new Build()).Choices.Should().BeEmpty();
        Sheet(new Build(Speeds: [])).Choices.Should().BeEmpty();
    }

    [Fact]
    public void A_view_only_account_cannot_change_the_clean_mode()
    {
        var sheet = Sheet(new Build(Speeds: ["quiet", "max"]), canControl: false);

        sheet.Choices.Should().HaveCount(2);
        sheet.CanChoose.Should().BeFalse();
    }

    [Fact]
    public void The_room_under_way_shows_only_while_cleaning_and_by_its_admin_name()
    {
        var build = new Build(Activity: "cleaning", Offered: ["Kitchen"], Current: "Kitchen");

        Sheet(build, labels: Labels(("Kitchen", "Kuchnia"))).CurrentAreaText.Should().Be("Cleaning Kuchnia");
        Sheet(build with { Activity = "docked" }).CurrentAreaText.Should().BeNull();
        Sheet(build with { Current = null }).CurrentAreaText.Should().BeNull();
    }

    [Fact]
    public void A_capability_with_no_control_is_listed_in_Advanced_only()
    {
        var build = new Build(Verbs: AllVerbs, Extra: true);

        Sheet(build, mode: ViewMode.Basic).Extras.Should().BeEmpty();
        Sheet(build, mode: ViewMode.Advanced).Extras.Should().ContainSingle()
            .Which.Should().Be(new VacuumExtra("Dust bin", $"61{CanonicalValueFormatter.SymbolSpace}%"));
        Sheet(new Build(Verbs: AllVerbs), mode: ViewMode.Advanced).Extras.Should().BeEmpty();
    }

    private sealed class Sender
    {
        public List<DeviceCommandValue> Sent { get; } = [];

        public Func<DeviceCommandValue, Task<bool>> Behaviour { get; set; } = _ => Task.FromResult(true);

        public Task<bool> Send(DeviceCommandValue value)
        {
            Sent.Add(value);
            return Behaviour(value);
        }
    }

    private static VacuumSheetViewModel Open(Sender sender, Build build, bool canControl = true)
    {
        var sut = new VacuumSheetViewModel(sender.Send);
        var (descriptor, state) = Make(build);
        sut.Update(VacuumSheet.From(descriptor, state, AreaNaming.From(descriptor, null), canControl, false, ViewMode.Basic));
        return sut;
    }

    private static readonly Build Rooms = new(Verbs: AllVerbs, Offered: ["Kitchen", "Lounge", "Hall"], Selected: [], Speeds: ["quiet", "max"], Speed: "quiet");

    private static string[] Tokens(DeviceCommandValue value) => [.. value.TokensValue ?? []];

    [Fact]
    public async Task Clean_with_areas_chosen_sets_them_and_then_starts_in_that_order()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms);

        sut.ToggleAreaCommand.Execute(sut.AreaChips[0]);
        sut.ToggleAreaCommand.Execute(sut.AreaChips[2]);
        sut.PrimaryText.Should().Be("Clean 2 areas");
        await sut.CleanCommand.ExecuteAsync(null);

        sender.Sent.Should().HaveCount(2);
        sender.Sent[0].Key.Should().Be(Areas);
        sender.Sent[0].Kind.Should().Be(CapabilityKind.TokenSet);
        Tokens(sender.Sent[0]).Should().Equal("Kitchen", "Hall");
        sender.Sent[1].Key.Should().Be("vacuum.command");
        sender.Sent[1].TokenValue.Should().Be("start");
    }

    [Fact]
    public async Task Clean_with_nothing_chosen_starts_without_touching_the_selection()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms);

        sut.PrimaryText.Should().Be("Clean everywhere");
        await sut.CleanCommand.ExecuteAsync(null);

        sender.Sent.Should().ContainSingle().Which.TokenValue.Should().Be("start");
    }

    [Fact]
    public async Task Clearing_a_selection_the_device_holds_sends_the_empty_set_that_means_the_whole_home()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms with { Selected = ["Lounge"] });
        sut.AreaChips.Single(chip => chip.IsSelected).Token.Should().Be("Lounge");

        sut.ToggleAreaCommand.Execute(sut.AreaChips[1]);
        await sut.CleanCommand.ExecuteAsync(null);

        sender.Sent.Should().HaveCount(2);
        Tokens(sender.Sent[0]).Should().BeEmpty();
        sender.Sent[0].Kind.Should().Be(CapabilityKind.TokenSet);
        sender.Sent[1].TokenValue.Should().Be("start");
    }

    [Fact]
    public async Task A_selection_the_device_refuses_stops_the_clean_and_the_chips_return_to_the_device_state()
    {
        var sender = new Sender { Behaviour = _ => Task.FromResult(false) };
        var sut = Open(sender, Rooms with { Selected = ["Lounge"] });

        sut.ToggleAreaCommand.Execute(sut.AreaChips[0]);
        await sut.CleanCommand.ExecuteAsync(null);

        sender.Sent.Should().ContainSingle().Which.Key.Should().Be(Areas);
        sut.AreaChips.Where(chip => chip.IsSelected).Select(chip => chip.Token).Should().Equal("Lounge");
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_sender_that_throws_leaves_the_sheet_usable_and_the_tap_does_not_crash()
    {
        var sender = new Sender { Behaviour = _ => throw new OperationCanceledException() };
        var sut = Open(sender, Rooms);

        sut.ToggleAreaCommand.Execute(sut.AreaChips[0]);
        await sut.CleanCommand.ExecuteAsync(null);
        await sut.PauseCommand.ExecuteAsync(null);
        await sut.ChooseCommand.ExecuteAsync(sut.ChoiceChips[1]);

        sut.IsBusy.Should().BeFalse();
        sut.AreaChips[0].IsSelected.Should().BeFalse();
        sut.ChoiceChips.Single(chip => chip.IsSelected).Token.Should().Be("quiet");
    }

    [Fact]
    public async Task A_repeated_tap_while_a_command_is_in_flight_sends_once()
    {
        var release = new TaskCompletionSource<bool>();
        var sender = new Sender { Behaviour = _ => release.Task };
        var sut = Open(sender, Rooms with { Activity = "cleaning" });

        var first = sut.PauseCommand.ExecuteAsync(null);
        var second = sut.PauseCommand.ExecuteAsync(null);
        var third = sut.DockCommand.ExecuteAsync(null);
        var fourth = sut.CleanCommand.ExecuteAsync(null);
        release.SetResult(true);
        await Task.WhenAll(first, second, third, fourth);

        sender.Sent.Should().ContainSingle().Which.TokenValue.Should().Be("pause");
        sut.PauseEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task Pause_stop_dock_and_locate_each_send_their_verb()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms with { Activity = "cleaning" });

        await sut.PauseCommand.ExecuteAsync(null);
        await sut.StopCommand.ExecuteAsync(null);
        await sut.DockCommand.ExecuteAsync(null);
        await sut.LocateCommand.ExecuteAsync(null);

        sender.Sent.Select(value => value.TokenValue).Should().Equal("pause", "stop", "return_to_base", "locate");
        sender.Sent.Should().NotBeEmpty().And.OnlyContain(value => value.Key == "vacuum.command" && value.Kind == CapabilityKind.Enum);
    }

    [Fact]
    public async Task A_verb_the_state_or_the_device_rules_out_is_not_sent()
    {
        var docked = new Sender();
        var dockedSheet = Open(docked, Rooms);
        var noVerbs = new Sender();
        var bare = Open(noVerbs, new Build());

        await dockedSheet.PauseCommand.ExecuteAsync(null);
        await dockedSheet.StopCommand.ExecuteAsync(null);
        await bare.CleanCommand.ExecuteAsync(null);
        await bare.LocateCommand.ExecuteAsync(null);

        docked.Sent.Should().BeEmpty();
        noVerbs.Sent.Should().BeEmpty();
        bare.ShowPrimary.Should().BeFalse();
        bare.HasSecondary.Should().BeFalse();
    }

    [Fact]
    public async Task A_view_only_account_sends_nothing_and_cannot_choose_areas_or_a_mode()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms with { Activity = "cleaning" }, canControl: false);

        sut.ToggleAreaCommand.Execute(sut.AreaChips[0]);
        await sut.CleanCommand.ExecuteAsync(null);
        await sut.PauseCommand.ExecuteAsync(null);
        await sut.StopCommand.ExecuteAsync(null);
        await sut.DockCommand.ExecuteAsync(null);
        await sut.LocateCommand.ExecuteAsync(null);
        await sut.ChooseCommand.ExecuteAsync(sut.ChoiceChips[1]);

        sender.Sent.Should().BeEmpty();
        sut.AreaChips.Should().NotBeEmpty().And.OnlyContain(chip => !chip.IsSelected);
        sut.PrimaryEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Choosing_a_clean_mode_sends_it_and_a_refusal_puts_the_reported_one_back()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms);

        await sut.ChooseCommand.ExecuteAsync(sut.ChoiceChips[1]);
        sender.Sent.Should().ContainSingle();
        sender.Sent[0].Key.Should().Be("vacuum.fanSpeed");
        sender.Sent[0].Kind.Should().Be(CapabilityKind.OpenEnum);
        sender.Sent[0].TextValue.Should().Be("max");
        sut.ChoiceChips[1].IsSelected.Should().BeTrue();

        sender.Behaviour = _ => Task.FromResult(false);
        await sut.ChooseCommand.ExecuteAsync(sut.ChoiceChips[0]);
        sut.ChoiceChips.Single(chip => chip.IsSelected).Token.Should().Be("quiet");
    }

    [Fact]
    public async Task Choosing_the_mode_already_reported_sends_nothing()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms);

        await sut.ChooseCommand.ExecuteAsync(sut.ChoiceChips[0]);

        sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_push_does_not_undo_a_choice_that_was_made_and_not_yet_sent_but_a_reported_one_replaces_it()
    {
        var sut = Open(new Sender(), Rooms);
        sut.ToggleAreaCommand.Execute(sut.AreaChips[0]);

        var (descriptor, state) = Make(Rooms with { Battery = 90 });
        var sheet = VacuumSheet.From(descriptor, state, AreaNaming.From(descriptor, null), true, false, ViewMode.Basic);
        sut.Update(sheet);
        sut.AreaChips[0].IsSelected.Should().BeTrue();

        var (_, reportedState) = Make(Rooms with { Selected = ["Kitchen"] });
        sut.Update(VacuumSheet.From(descriptor, reportedState, AreaNaming.From(descriptor, null), true, false, ViewMode.Basic));
        sut.AreaChips[0].IsSelected.Should().BeTrue();

        var (_, movedOn) = Make(Rooms with { Selected = ["Hall"] });
        sut.Update(VacuumSheet.From(descriptor, movedOn, AreaNaming.From(descriptor, null), true, false, ViewMode.Basic));
        sut.AreaChips.Where(chip => chip.IsSelected).Select(chip => chip.Token).Should().Equal("Hall");
    }

    [Fact]
    public void The_sheet_of_a_device_with_nothing_optional_is_just_state()
    {
        var sut = Open(new Sender(), new Build(DeclareBattery: false));

        sut.HasAreas.Should().BeFalse();
        sut.HasBattery.Should().BeFalse();
        sut.HasChoices.Should().BeFalse();
        sut.HasCurrentArea.Should().BeFalse();
        sut.HasExtras.Should().BeFalse();
        sut.ShowPrimary.Should().BeFalse();
        sut.ShowPause.Should().BeFalse();
        sut.ShowDock.Should().BeFalse();
        sut.ShowLocate.Should().BeFalse();
    }

    private static TypedDeviceDetailResponse Detail(Guid id, Build build, bool canControl = true)
    {
        var (descriptor, state) = Make(build);
        return TestData.CreateDeviceDetail(id, canControl) with { AvailabilityDescriptor = descriptor, CanonicalState = state };
    }

    private static DeviceDetailViewModel Sheet(FakeReeveApiClient api) =>
        new(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

    [Fact]
    public async Task A_vacuum_opens_the_vacuum_sheet_with_the_admins_area_names()
    {
        var id = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Detail(id, Rooms with { Offered = ["Kitchen", "11001"] })),
            AreaLabelsHandler = (_, _) => Task.FromResult(new DeviceAreaLabelsResponse(Labels(("11001", "Salon")))),
        };
        var sut = Sheet(api);

        await sut.LoadAsync(id);

        sut.SheetKind.Should().Be(DeviceSheetKind.Vacuum);
        sut.Vacuum.AreaChips.Select(chip => chip.Name).Should().Equal("Kitchen", "Salon");
    }

    [Fact]
    public async Task Clean_on_the_sheet_sends_the_areas_then_start_to_the_device_in_order()
    {
        var id = Guid.NewGuid();
        var commands = new List<DeviceCommand>();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Detail(id, Rooms)),
            SendCanonicalCommandHandler = (deviceId, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), deviceId, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        sut.Vacuum.ToggleAreaCommand.Execute(sut.Vacuum.AreaChips[1]);
        await sut.Vacuum.CleanCommand.ExecuteAsync(null);

        commands.Should().HaveCount(2);
        commands.Should().NotBeEmpty().And.OnlyContain(command => command.DeviceType == DeviceType.Vacuum && command.Values.Count == 1);
        commands[0].Values[0].Key.Should().Be(Areas);
        commands[0].Values[0].TokensValue.Should().Equal("Lounge");
        commands[1].Values[0].TokenValue.Should().Be("start");
    }

    [Fact]
    public async Task A_refused_command_shows_a_notice_reads_the_device_back_and_restores_the_chips()
    {
        var id = Guid.NewGuid();
        var reads = 0;
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => { reads++; return Task.FromResult(Detail(id, Rooms)); },
            SendCanonicalCommandHandler = (_, _, _) => throw new ApiException(503, "The server is busy."),
        };
        var sut = Sheet(api);
        await sut.LoadAsync(id);
        var readsBefore = reads;

        sut.Vacuum.ToggleAreaCommand.Execute(sut.Vacuum.AreaChips[0]);
        await sut.Vacuum.CleanCommand.ExecuteAsync(null);

        sut.StatusMessage.Should().NotBeNullOrWhiteSpace();
        reads.Should().BeGreaterThan(readsBefore);
        sut.Vacuum.AreaChips.Should().NotBeEmpty().And.OnlyContain(chip => !chip.IsSelected);
        sut.Vacuum.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_view_only_account_sends_no_command_from_the_sheet()
    {
        var id = Guid.NewGuid();
        var sent = 0;
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Detail(id, Rooms with { Activity = "cleaning" }, canControl: false)),
            SendCanonicalCommandHandler = (_, _, _) => { sent++; throw new InvalidOperationException(); },
        };
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        await sut.Vacuum.CleanCommand.ExecuteAsync(null);
        await sut.Vacuum.PauseCommand.ExecuteAsync(null);
        await sut.Vacuum.LocateCommand.ExecuteAsync(null);

        sent.Should().Be(0);
        sut.Header!.ViewOnly.Should().BeTrue();
    }

    [Fact]
    public async Task A_critical_command_arms_the_confirmation_before_anything_is_sent()
    {
        var id = Guid.NewGuid();
        var sent = 0;
        var detail = Detail(id, Rooms with { Activity = "cleaning" });
        var critical = detail with
        {
            AvailabilityDescriptor = detail.AvailabilityDescriptor! with
            {
                Capabilities = [.. detail.AvailabilityDescriptor.Capabilities.Select(c => c.Key == "vacuum.command" ? c with { IsCritical = true } : c)],
            },
        };
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(critical),
            SendCanonicalCommandHandler = (deviceId, command, _) =>
            {
                sent++;
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), deviceId, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        await sut.Vacuum.DockCommand.ExecuteAsync(null);
        sent.Should().Be(0);
        sut.ShowConfirm.Should().BeTrue();

        await sut.Vacuum.DockCommand.ExecuteAsync(null);
        sent.Should().Be(1);
    }

    private static (FakeReeveApiClient Api, List<DeviceCommand> Commands, TypedDeviceDetailResponse Detail) CriticalVacuum(Guid id, Build build)
    {
        var commands = new List<DeviceCommand>();
        var detail = Detail(id, build);
        var critical = detail with
        {
            AvailabilityDescriptor = detail.AvailabilityDescriptor! with
            {
                Capabilities = [.. detail.AvailabilityDescriptor.Capabilities.Select(c => c.Key == "vacuum.command" ? c with { IsCritical = true } : c)],
            },
        };
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(critical),
            SendCanonicalCommandHandler = (deviceId, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), deviceId, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        return (api, commands, critical);
    }

    [Fact]
    public async Task A_different_verb_does_not_confirm_the_armed_one()
    {
        var id = Guid.NewGuid();
        var (api, commands, _) = CriticalVacuum(id, Rooms with { Activity = "cleaning" });
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        await sut.Vacuum.DockCommand.ExecuteAsync(null);
        await sut.Vacuum.LocateCommand.ExecuteAsync(null);

        commands.SelectMany(command => command.Values).Should().NotContain(value => value.TokenValue == "return_to_base");
    }

    [Fact]
    public async Task A_different_verb_re_arms_and_its_own_second_tap_sends_it_with_the_button_naming_it()
    {
        var id = Guid.NewGuid();
        var (api, commands, _) = CriticalVacuum(id, Rooms with { Activity = "cleaning" });
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        await sut.Vacuum.DockCommand.ExecuteAsync(null);
        sut.PendingConfirmText.Should().Be("Confirm Return to base?");
        await sut.Vacuum.StopCommand.ExecuteAsync(null);
        sut.PendingConfirmText.Should().Be("Confirm Stop?");
        commands.Should().BeEmpty();

        await sut.ConfirmPendingCommand.ExecuteAsync(null);

        commands.Should().ContainSingle().Which.Values.Single().TokenValue.Should().Be("stop");
        sut.PendingConfirmText.Should().BeEmpty();
    }

    [Fact]
    public async Task Clean_after_an_armed_verb_arms_start_and_never_sends_the_armed_one()
    {
        var id = Guid.NewGuid();
        var (api, commands, _) = CriticalVacuum(id, Rooms with { Activity = "cleaning" });
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        await sut.Vacuum.PauseCommand.ExecuteAsync(null);
        await sut.Vacuum.CleanCommand.ExecuteAsync(null);

        commands.Should().BeEmpty();
        sut.PendingConfirmText.Should().Be("Confirm Clean?");
    }

    [Fact]
    public async Task A_choice_among_the_tokens_of_a_critical_row_is_confirmed_only_by_the_same_choice()
    {
        var id = Guid.NewGuid();
        var (api, commands, _) = CriticalVacuum(id, Rooms with { Activity = "cleaning" });
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        await sut.PressCapabilityAsync("vacuum.command", DeviceCommandValue.Enum("vacuum.command", "locate"));
        await sut.PressCapabilityAsync("vacuum.command", DeviceCommandValue.Enum("vacuum.command", "pause"));
        commands.Should().BeEmpty();
        sut.IsArmedFor("vacuum.command").Should().BeTrue();

        await sut.PressCapabilityAsync("vacuum.command", DeviceCommandValue.Enum("vacuum.command", "pause"));

        commands.Should().ContainSingle().Which.Values.Single().TokenValue.Should().Be("pause");
    }

    [Fact]
    public async Task Clean_everywhere_over_a_stale_selection_sends_the_empty_set_first()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms with { Selected = ["Gone"] });

        sut.PrimaryText.Should().Be("Clean everywhere");
        await sut.CleanCommand.ExecuteAsync(null);

        sender.Sent.Should().HaveCount(2);
        sender.Sent[0].Key.Should().Be(Areas);
        Tokens(sender.Sent[0]).Should().BeEmpty();
        sender.Sent[1].TokenValue.Should().Be("start");
    }

    [Fact]
    public async Task Clean_over_a_partly_stale_selection_sends_only_the_offered_chosen_area()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms with { Selected = ["Kitchen", "Gone"] });

        sut.PrimaryText.Should().Be("Clean 1 area");
        await sut.CleanCommand.ExecuteAsync(null);

        Tokens(sender.Sent[0]).Should().Equal("Kitchen");
        sender.Sent[1].TokenValue.Should().Be("start");
    }

    [Fact]
    public async Task Clean_everywhere_with_no_reported_selection_sends_the_empty_set_first()
    {
        var sender = new Sender();
        var sut = Open(sender, Rooms with { Selected = null });

        await sut.CleanCommand.ExecuteAsync(null);

        sender.Sent.Select(value => value.Key).Should().Equal(Areas, "vacuum.command");
    }

    [Fact]
    public void A_vacuum_that_can_be_started_can_be_halted()
    {
        var sheet = Sheet(new Build(Activity: "cleaning", Verbs: ["start", "stop", "locate"]));

        sheet.IsEnabled("start").Should().BeTrue();
        new[] { "stop", "pause", "return_to_base" }.Should().Contain(verb => sheet.IsEnabled(verb));
    }

    [Fact]
    public void A_name_an_administrator_set_is_never_drawn_as_the_fallback()
    {
        var sheet = Sheet(
            new Build(Verbs: AllVerbs, Offered: ["11001", "11002"]),
            labels: Labels(("11001", "Unnamed area by the stairs")));

        sheet.Areas.Select(area => area.IsUnnamed).Should().Equal(false, true);
    }

    [Fact]
    public void Area_names_arriving_after_the_sheet_opened_keep_the_chips_and_the_choice_made_meanwhile()
    {
        var sut = Open(new Sender(), Rooms with { Offered = ["Kitchen", "11001"] });
        var chips = sut.AreaChips.ToArray();
        sut.ToggleAreaCommand.Execute(chips[1]);

        var (descriptor, state) = Make(Rooms with { Offered = ["Kitchen", "11001"] });
        sut.Update(VacuumSheet.From(descriptor, state, AreaNaming.From(descriptor, Labels(("11001", "Salon"))), true, false, ViewMode.Basic));

        sut.AreaChips.Should().Equal(chips);
        chips[1].Name.Should().Be("Salon");
        chips[1].IsUnnamed.Should().BeFalse();
        chips[1].IsSelected.Should().BeTrue();
    }

    [Fact]
    public async Task A_command_pressed_while_another_is_in_flight_says_so()
    {
        var id = Guid.NewGuid();
        var release = new TaskCompletionSource();
        var calls = 0;
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Detail(id, Rooms with { Activity = "cleaning" })),
            SendCanonicalCommandHandler = async (deviceId, command, _) =>
            {
                calls++;
                await release.Task;
                return new DeviceCommandResponse(Guid.NewGuid(), deviceId, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            },
        };
        var sut = Sheet(api);
        await sut.LoadAsync(id);

        var first = sut.PressCapabilityAsync("vacuum.command", DeviceCommandValue.Enum("vacuum.command", "locate"));
        await sut.Vacuum.PauseCommand.ExecuteAsync(null);

        sut.StatusMessage.Should().NotBeNullOrWhiteSpace();
        calls.Should().Be(1);
        release.SetResult();
        await first;
    }
}

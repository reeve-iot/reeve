using AwesomeAssertions;
using Reeve.Mobile.Core.Services.ActionFlows;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public sealed class ThreadDatasetFulfillerTests
{
    private const string HomeId = "DEAD00BEEF00CAFE";
    private const string OtherId = "1111222233334444";
    private const string StrayId = "AAAABBBBCCCCDDDD";
    private const string HomeTlv = "0E080000000000010000SECRETHOME";
    private const string OtherTlv = "0E080000000000020000SECRETOTHER";

    private readonly FakeThreadCredentialsBoundary credentials = new();
    private readonly ScriptedChooser chooser = new();

    private static ThreadNetworkInfo Net(string name, string id, string tlv) => new(name, id, tlv);

    private static ClientValueRequest Request(string ids, string? names = null)
    {
        var hints = new Dictionary<string, string> { [ThreadDatasetFulfiller.ExtendedPanIdsHint] = ids };
        if (names is not null)
        {
            hints[ThreadDatasetFulfiller.NetworkNamesHint] = names;
        }

        return new ClientValueRequest(ThreadDatasetFulfiller.ThreadKind, "Use this phone's network", hints);
    }

    private Task<ClientValueOutcome> FulfilAsync(ClientValueRequest request) =>
        new ThreadDatasetFulfiller(credentials).FulfilAsync(request, chooser, CancellationToken.None);

    private void PhoneKnows(params ThreadNetworkInfo[] networks) =>
        credentials.GetAllActiveHandler = _ => Task.FromResult(ThreadCredentialsResult.Ok(networks));

    [Fact]
    public async Task One_network_Reeve_sees_is_confirmed_by_name_and_extended_pan_id_then_supplied()
    {
        PhoneKnows(Net("Stray", StrayId, "x"), Net("Home", HomeId, HomeTlv));

        var outcome = await FulfilAsync(Request($"{HomeId},{OtherId}", "Home,Other"));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Supplied);
        outcome.Value.Should().Be(HomeTlv);
        chooser.Picks.Should().BeEmpty("a single candidate needs no pick");
        var confirm = chooser.Confirms.Should().ContainSingle().Subject;
        confirm.Message.Should().Contain("Home").And.Contain(HomeId);
        confirm.Message.Should().NotContain(HomeTlv, "the dataset is never put on screen");
    }

    [Fact]
    public async Task Extended_pan_ids_match_whatever_the_case_or_separators()
    {
        PhoneKnows(Net("Home", HomeId.ToLowerInvariant(), HomeTlv));

        var outcome = await FulfilAsync(Request("de:ad:00:be:ef:00:ca:fe"));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Supplied);
    }

    [Fact]
    public async Task Uppercase_phone_ids_match_lowercase_hints()
    {
        PhoneKnows(Net("Home", HomeId.ToUpperInvariant(), HomeTlv));

        var outcome = await FulfilAsync(Request(HomeId.ToLowerInvariant(), "Home"));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Supplied);
        outcome.Value.Should().Be(HomeTlv);
    }

    [Fact]
    public async Task Three_phone_networks_and_three_lowercase_hints_ask_which_one()
    {
        PhoneKnows(Net("NEST", "58300AA49A152BC0", "a"), Net("Aqara", "EC7F0D6FEFCCE939", "b"), Net("OT", "B674176881240837", "c"));

        var outcome = await FulfilAsync(Request("58300aa49a152bc0,b674176881240837,ec7f0d6fefcce939", "NEST,OT,Aqara"));

        chooser.Picks.Should().ContainSingle().Which.Choices.Select(choice => choice.Title).Should().Equal("NEST", "Aqara", "OT");
        outcome.Kind.Should().Be(ClientValueOutcomeKind.Supplied);
        outcome.Value.Should().Be("a");
    }

    [Fact]
    public async Task One_match_among_three_phone_networks_is_confirmed_without_a_pick()
    {
        PhoneKnows(Net("NEST", "58300AA49A152BC0", "a"), Net("Aqara", "EC7F0D6FEFCCE939", "b"), Net("OT", "B674176881240837", "c"));

        var outcome = await FulfilAsync(Request("ec7f0d6fefcce939"));

        chooser.Picks.Should().BeEmpty();
        chooser.Confirms.Should().ContainSingle().Which.Message.Should().Contain("Aqara");
        outcome.Value.Should().Be("b");
    }

    [Fact]
    public async Task A_matched_network_with_no_dataset_is_never_supplied()
    {
        PhoneKnows(Net("Home", HomeId, string.Empty));

        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.NothingToOffer);
        outcome.Value.Should().BeNull();
    }

    [Fact]
    public async Task The_match_is_noted_for_the_device_log_with_ids_and_counts_but_never_a_dataset()
    {
        PhoneKnows(Net("Home", HomeId, HomeTlv), Net("Stray", StrayId, "x"));

        await FulfilAsync(Request(HomeId));

        var note = credentials.Notes.Should().ContainSingle().Subject;
        note.Should().Contain("reeve sees 1").And.Contain("phone knows 2").And.Contain("matched 1").And.Contain(HomeId);
        note.Should().NotContain(HomeTlv);
    }

    [Fact]
    public async Task A_consent_screen_still_open_says_so_and_does_not_fall_back_or_blame_Play_services()
    {
        credentials.GetAllActiveHandler = _ => Task.FromResult(ThreadCredentialsResult.Busy);

        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Unavailable);
        outcome.Message.Should().Be(ThreadDatasetFulfiller.ConsentStillOpen).And.NotBe(ThreadDatasetFulfiller.CouldNotReadPhone);
        credentials.GetPreferredCallCount.Should().Be(0);
    }

    [Fact]
    public async Task An_abandoned_or_cancelled_consent_is_declined_without_a_fallback()
    {
        credentials.GetAllActiveHandler = _ => Task.FromResult(ThreadCredentialsResult.Declined);

        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Declined);
        credentials.GetPreferredCallCount.Should().Be(0);
    }

    [Fact]
    public async Task An_extended_pan_id_with_a_0x_prefix_matches()
    {
        PhoneKnows(Net("Home", HomeId, HomeTlv));

        var outcome = await FulfilAsync(Request($"0x{HomeId}"));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Supplied);
    }

    [Fact]
    public async Task A_failed_active_query_and_a_phone_with_no_preferred_network_say_the_phone_knows_none()
    {
        credentials.GetAllActiveHandler = _ => Task.FromResult(ThreadCredentialsResult.Failed);
        credentials.GetPreferredHandler = _ => Task.FromResult(ThreadCredentialsResult.Ok([]));

        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.NothingToOffer);
        outcome.Message.Should().Contain("This phone knows: none");
    }

    [Fact]
    public async Task Several_matching_networks_let_the_user_pick_and_the_pick_is_what_is_confirmed_and_supplied()
    {
        PhoneKnows(Net("Home", HomeId, HomeTlv), Net("Other", OtherId, OtherTlv));
        chooser.PickIndex = 1;

        var outcome = await FulfilAsync(Request($"{HomeId},{OtherId}"));

        var pick = chooser.Picks.Should().ContainSingle().Subject;
        pick.Choices.Select(choice => choice.Title).Should().Equal("Home", "Other");
        pick.Choices.Select(choice => choice.Detail).Should().NotBeEmpty().And.OnlyContain(detail => !detail.Contains("SECRET"));
        chooser.Confirms.Should().ContainSingle().Which.Message.Should().Contain("Other").And.Contain(OtherId);
        outcome.Value.Should().Be(OtherTlv);
    }

    [Fact]
    public async Task Backing_out_of_the_pick_supplies_nothing_and_asks_no_confirmation()
    {
        PhoneKnows(Net("Home", HomeId, HomeTlv), Net("Other", OtherId, OtherTlv));
        chooser.PickIndex = null;

        var outcome = await FulfilAsync(Request($"{HomeId},{OtherId}"));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Declined);
        outcome.Value.Should().BeNull();
        chooser.Confirms.Should().BeEmpty();
    }

    [Fact]
    public async Task Declining_the_confirmation_supplies_nothing()
    {
        PhoneKnows(Net("Home", HomeId, HomeTlv));
        chooser.ConfirmAnswer = false;

        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Declined);
        outcome.Value.Should().BeNull();
    }

    [Fact]
    public async Task No_network_in_common_says_what_Reeve_sees_and_what_the_phone_knows_and_supplies_nothing()
    {
        PhoneKnows(Net("Stray", StrayId, "x"));

        var outcome = await FulfilAsync(Request($"{HomeId},{OtherId}", "Home,Other"));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.NothingToOffer);
        outcome.Value.Should().BeNull();
        outcome.Message.Should().Contain("Home").And.Contain(HomeId).And.Contain("Other").And.Contain(OtherId);
        outcome.Message.Should().Contain("Stray").And.Contain(StrayId);
        chooser.Picks.Should().BeEmpty();
        chooser.Confirms.Should().BeEmpty();
    }

    [Fact]
    public async Task A_phone_that_knows_no_network_is_told_so()
    {
        PhoneKnows();

        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.NothingToOffer);
        outcome.Message.Should().Contain("none");
    }

    [Fact]
    public async Task Hints_without_names_still_list_the_ids()
    {
        PhoneKnows();

        var outcome = await FulfilAsync(Request($"{HomeId},{OtherId}", "OnlyOneName"));

        outcome.Message.Should().Contain(HomeId).And.Contain(OtherId);
    }

    [Fact]
    public async Task Nothing_seen_by_Reeve_never_asks_the_phone_anything()
    {
        var outcome = await FulfilAsync(new ClientValueRequest(
            ThreadDatasetFulfiller.ThreadKind, "t", new Dictionary<string, string>()));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.NothingToOffer);
        credentials.GetAllActiveCallCount.Should().Be(0);
        credentials.GetPreferredCallCount.Should().Be(0);
    }

    [Fact]
    public async Task A_refused_consent_is_final_and_does_not_fall_back_to_the_preferred_network()
    {
        credentials.GetAllActiveHandler = _ => Task.FromResult(ThreadCredentialsResult.Declined);

        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Declined);
        credentials.GetPreferredCallCount.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_active_query_falls_back_to_the_preferred_network()
    {
        credentials.GetAllActiveHandler = _ => Task.FromResult(ThreadCredentialsResult.Failed);
        credentials.GetPreferredHandler = _ => Task.FromResult(ThreadCredentialsResult.Ok([Net("Home", HomeId, HomeTlv)]));

        var outcome = await FulfilAsync(Request(HomeId));

        credentials.GetPreferredCallCount.Should().Be(1);
        outcome.Value.Should().Be(HomeTlv);
    }

    [Fact]
    public async Task A_refused_fallback_is_a_decline_and_two_failures_are_unavailable()
    {
        credentials.GetAllActiveHandler = _ => Task.FromResult(ThreadCredentialsResult.Failed);
        credentials.GetPreferredHandler = _ => Task.FromResult(ThreadCredentialsResult.Declined);
        (await FulfilAsync(Request(HomeId))).Kind.Should().Be(ClientValueOutcomeKind.Declined);

        credentials.GetPreferredHandler = _ => Task.FromResult(ThreadCredentialsResult.Failed);
        var outcome = await FulfilAsync(Request(HomeId));

        outcome.Kind.Should().Be(ClientValueOutcomeKind.Unavailable);
        outcome.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task The_dataset_reaches_no_string_form_of_any_result_or_question()
    {
        PhoneKnows(Net("Home", HomeId, HomeTlv), Net("Other", OtherId, OtherTlv));

        var supplied = await FulfilAsync(Request($"{HomeId},{OtherId}"));
        chooser.ConfirmAnswer = false;
        var declined = await FulfilAsync(Request($"{HomeId},{OtherId}"));

        var everythingShown = chooser.Picks.SelectMany(p => new[] { p.Title, p.Message }.Concat(p.Choices.SelectMany(c => new[] { c.Title, c.Detail })))
            .Concat(chooser.Confirms.SelectMany(c => new[] { c.Title, c.Message, c.Accept, c.Cancel }))
            .Append(supplied.ToString())
            .Append(declined.ToString())
            .Append(Net("Home", HomeId, HomeTlv).ToString());

        everythingShown.Should().NotBeEmpty().And.OnlyContain(text => !text.Contains("SECRET"));
    }
}

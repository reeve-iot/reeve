using System.Reflection;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Reeve.Contracts;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class BackupCodesLowInterstitialTests
{
    [Fact]
    public void Every_label_the_interstitial_renders_is_present_and_distinct()
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(BackupCodesLowViewModel.Eyebrow)] = BackupCodesLowViewModel.Eyebrow,
            [nameof(BackupCodesLowViewModel.Headline)] = BackupCodesLowViewModel.Headline,
            [nameof(BackupCodesLowViewModel.Explanation)] = BackupCodesLowViewModel.Explanation,
            [nameof(BackupCodesLowViewModel.RegenerateActionLabel)] = BackupCodesLowViewModel.RegenerateActionLabel,
            [nameof(BackupCodesLowViewModel.LaterActionLabel)] = BackupCodesLowViewModel.LaterActionLabel,
        };

        using var scope = new AssertionScope();

        foreach (var (name, value) in labels)
        {
            value.Should().NotBeNullOrWhiteSpace(
                "{0} is rendered through x:Static; blank, it is a control the user cannot find and nothing "
                + "reports it", name);
        }

        labels.Values.Should().OnlyHaveUniqueItems();

        var declared = typeof(BackupCodesLowViewModel)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string))
            .Select(f => f.Name)
            .ToList();

        declared.Should().BeSubsetOf(
            labels.Keys,
            "a string this view-model declares and this list does not name is copy nothing in the repo has read");
    }

    [Fact]
    public async Task Later_leaves_and_takes_the_user_nowhere_else()
    {
        var navigator = new FakeNavigator();
        var sut = new BackupCodesLowViewModel(navigator);

        await sut.LaterCommand.ExecuteAsync(null);

        navigator.Routes.Should().Equal(["back"]);
        navigator.SecurityNavigations.Should().Be(0);
    }

    [Fact]
    public async Task Generate_new_codes_dismisses_first_and_then_opens_the_security_screen()
    {
        var navigator = new FakeNavigator();
        var sut = new BackupCodesLowViewModel(navigator);

        await sut.RegenerateCommand.ExecuteAsync(null);

        navigator.Routes.Should().Equal(["back", "security"]);
    }

    [Fact]
    public async Task The_password_door_raises_the_warning_after_it_has_landed_the_user_at_home()
    {
        var h = LoginHarness(lowBackupCodes: true);

        await h.SignInAsync();

        h.Navigator.Routes.Should().Equal(["home", "backup-codes-low"]);
    }

    [Fact]
    public async Task The_password_door_says_nothing_when_the_account_is_not_running_low()
    {
        var h = LoginHarness(lowBackupCodes: false);

        await h.SignInAsync();

        h.Navigator.Routes.Should().Equal(["home"]);
        h.Navigator.BackupCodesLowNavigations.Should().Be(0);
    }

    [Fact]
    public async Task The_two_factor_door_raises_the_warning_after_the_sign_in_lands()
    {
        var h = ChallengeHarness(lowBackupCodes: true);
        h.Sut.Initialize();
        h.Sut.ChooseBackupCodeCommand.Execute(null);
        h.Sut.BackupCode = "AAAAA-BBBBB";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.Routes.Should().Equal(["home", "backup-codes-low"]);
    }

    [Fact]
    public async Task The_two_factor_door_says_nothing_when_the_account_is_not_running_low()
    {
        var h = ChallengeHarness(lowBackupCodes: false);
        h.Sut.Initialize();
        h.Sut.ChooseTotpCommand.Execute(null);
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.Routes.Should().Equal(["home"]);
    }

    private static LoginClientResponse SignedIn(bool lowBackupCodes) =>
        new(false, false, null, TestData.DefaultUser, null) { LowBackupCodes = lowBackupCodes };

    private sealed record LoginFixture(LoginViewModel Sut, FakeNavigator Navigator)
    {
        public async Task SignInAsync()
        {
            Sut.ServerBaseUrl = "https://home.example.local/";
            await Sut.ContinueCommand.ExecuteAsync(null);
            Sut.UserName = "alex";
            Sut.Password = "hunter2";
            await Sut.SignInCommand.ExecuteAsync(null);
        }
    }

    private static LoginFixture LoginHarness(bool lowBackupCodes)
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(SignedIn(lowBackupCodes)),
        };

        var navigator = new FakeNavigator();
        var binding = new ChallengeBinding();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding);

        var sut = new LoginViewModel(
            session, navigator, new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), binding);

        return new LoginFixture(sut, navigator);
    }

    private sealed record ChallengeFixture(TwoFactorChallengeViewModel Sut, FakeNavigator Navigator);

    private static ChallengeFixture ChallengeHarness(bool lowBackupCodes)
    {
        var authApi = new FakeAuthApiClient
        {
            VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(SignedIn(lowBackupCodes)),
        };

        var navigator = new FakeNavigator();
        var binding = new ChallengeBinding();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding);

        var state = new TwoFactorChallengeState();
        state.Begin(
            "challenge-token",
            [TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.BackupCodeMethod]);

        binding.Mint();

        var sut = new TwoFactorChallengeViewModel(
            session,
            navigator,
            state,
            binding,
            new FakeBootstrapPasswordFlowState(),
            new PasskeyLoginCoordinator(session, new FakePasskeyAuthenticator()));

        return new ChallengeFixture(sut, navigator);
    }
}

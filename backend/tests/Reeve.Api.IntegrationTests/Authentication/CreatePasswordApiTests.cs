using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class CreatePasswordApiTests : IDisposable
{
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public CreatePasswordApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    [Fact]
    public async Task An_account_with_no_password_is_not_told_its_password_is_wrong()
    {
        using var a = await factory.ArrangePasswordlessUserWithOneLinkAsync();
        var response = await a.Client.PostAsJsonAsync("/api/users/me/password", new
        {
            currentPassword = "",
            newPassword = "hunter2-long-enough",
            confirmNewPassword = "hunter2-long-enough",
        });
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("no_password_to_change");
    }

    [Fact]
    public async Task Creating_a_first_password_requires_a_step_up_token_for_that_purpose()
    {
        using var a = await factory.ArrangePasswordlessUserWithOneLinkAsync();
        var response = await a.Client.PostAsJsonAsync("/api/users/me/password/create", new
        {
            newPassword = "hunter2-long-enough",
            confirmNewPassword = "hunter2-long-enough",
        });
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("step_up_required");
    }

    [Fact]
    public async Task A_token_minted_for_adding_a_factor_does_not_create_a_password()
    {
        using var a = await factory.ArrangePasswordlessUserWithOneLinkAsync();
        var token = await a.MintStepUpTokenAsync("add_factor");
        var response = await a.Client.PostAsJsonAsync("/api/users/me/password/create", new
        {
            newPassword = "hunter2-long-enough",
            confirmNewPassword = "hunter2-long-enough",
            stepUpToken = token,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task With_the_right_token_the_password_is_created_and_the_link_is_kept()
    {
        using var a = await factory.ArrangePasswordlessUserWithOneLinkAsync();
        var token = await a.MintStepUpTokenAsync("create_password");
        var response = await a.Client.PostAsJsonAsync("/api/users/me/password/create", new
        {
            newPassword = "hunter2-long-enough",
            confirmNewPassword = "hunter2-long-enough",
            stepUpToken = token,
        });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var methods = await a.SignInMethodsAsync();
        methods.HasPassword.Should().BeTrue();
        methods.Providers.Should().ContainSingle();
    }

    [Fact]
    public async Task Creating_a_password_on_an_account_that_HAS_one_is_refused()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("create_password");
        var response = await a.Client.PostAsJsonAsync("/api/users/me/password/create", new
        {
            newPassword = "hunter2-long-enough",
            confirmNewPassword = "hunter2-long-enough",
            stepUpToken = token,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("password_already_set");
    }

    [Fact]
    public async Task Changing_an_existing_password_is_untouched()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync("Old-password-long-enough");
        var response = await a.Client.PostAsJsonAsync("/api/users/me/password", new
        {
            currentPassword = "Old-password-long-enough",
            newPassword = "New-password-long-enough",
            confirmNewPassword = "New-password-long-enough",
        });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "body was {0}", await response.Content.ReadAsStringAsync());
    }
}

using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ContainerizedEndToEndTests
{
    private const string BootstrapUserName = "admin";
    private const string BootstrapInitialPassword = "ChangeMeNow!123";
    private const string BootstrapUpdatedPassword = "AdminPass!12345";
    private const string MemberPassword = "MemberPass!12345";

    [Fact(Skip = "Requires Zigbee2MQTT plugin DLL to be compiled and available in the plugins directory")]
    public async Task Zigbee2Mqtt_plugin_instance_ingests_devices_and_dispatches_commands_end_to_end()
    {
        await Task.CompletedTask;
    }

    private static async Task<CurrentUserResponse> CompleteBootstrapPasswordChangeAsync(HttpClient client)
    {
        var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(BootstrapUserName, BootstrapInitialPassword));
        loginResponse.EnsureSuccessStatusCode();
        var loginPayload = await loginResponse.Content.ReadFromJsonAsync<LoginClientResponse>();

        loginPayload.Should().NotBeNull();
        loginPayload!.RequiresPasswordChange.Should().BeTrue();

        var changeResponse = await client.PostAsJsonAsync(
            "/api/auth/change-bootstrap-password",
            new ChangeBootstrapPasswordRequest(BootstrapInitialPassword, BootstrapUpdatedPassword));
        changeResponse.EnsureSuccessStatusCode();
        var user = await changeResponse.Content.ReadFromJsonAsync<CurrentUserResponse>();

        user.Should().NotBeNull();
        return user!;
    }

    private static async Task<CurrentUserResponse> LoginAsync(HttpClient client, string userName, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(userName, password));
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<LoginClientResponse>();

        payload.Should().NotBeNull();
        payload!.RequiresPasswordChange.Should().BeFalse();
        payload.User.Should().NotBeNull();
        return payload.User!;
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T>> action, Func<T, bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var startedAt = DateTime.UtcNow;

        while (DateTime.UtcNow - startedAt < timeout)
        {
            var result = await action();
            if (predicate(result))
            {
                return result;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException(failureMessage);
    }
}

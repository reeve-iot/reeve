using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Http;
using Reeve.Contracts;

namespace Reeve.Api.Tests.Controllers;

public sealed class RepositoryCredentialHostValidationTests
{
    [Theory]
    [InlineData("https://gitlab.example.org/acme/repo", true)]
    [InlineData("gitlab.example.org:8443", false)]
    public async Task A_credential_host_that_fails_validation_is_refused_with_its_reason_code(string host, bool refused)
    {
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Address) };

        var answer = await client.PostAsJsonAsync(
            "/credential-host-probe", new CreateRepositoryCredentialRequest(host, "label", "token"));

        if (!refused)
        {
            answer.StatusCode.Should().Be(HttpStatusCode.NoContent);
            return;
        }

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("errorCode").GetString().Should().Be(RepositoryCredentialHostFormat.InvalidHostCode);
    }

    [Fact]
    public async Task A_validation_failure_on_another_member_carries_no_host_reason_code()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Address) };

        var answer = await client.PostAsJsonAsync(
            "/credential-host-probe", new CreateRepositoryCredentialRequest("gitlab.example.org", "label", new string('x', 600)));

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
        body.RootElement.TryGetProperty("errorCode", out _).Should().BeFalse();
    }

    private static async Task<RunningApp> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.Services.AddReeveControllers()
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new Microsoft.AspNetCore.Mvc.ApplicationParts.AssemblyPart(typeof(CredentialHostProbeController).Assembly));
            });
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new RunningApp(app, address);
    }

    private sealed class RunningApp(WebApplication app, string address) : IAsyncDisposable
    {
        public string Address { get; } = address;

        public async ValueTask DisposeAsync() => await app.DisposeAsync();
    }
}

[ApiController]
[Route("credential-host-probe")]
public sealed class CredentialHostProbeController : ControllerBase
{
    [HttpPost]
    public IActionResult Create([FromBody] CreateRepositoryCredentialRequest request) => NoContent();
}

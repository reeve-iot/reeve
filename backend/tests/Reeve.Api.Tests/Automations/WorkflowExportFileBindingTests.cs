using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Http;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.Tests.Automations;

public sealed class WorkflowExportFileBindingTests
{
    private static string ImportBody(string member) =>
        "{\"definition\":{\"schemaVersion\":\"1.0\",\"exportedAtUtc\":\"2026-05-01T00:00:00+00:00\",\"name\":\"Older export\","
        + "\"definitionJson\":\"{}\"," + member + "}}";

    [Theory]
    [InlineData("\"checkpointPolicyJson\":null")]
    [InlineData("\"checkpointPolicyJson\":\"{}\"")]
    [InlineData("\"checkpointPolicyJson\":{\"Mode\":\"EveryBlock\"}")]
    public async Task An_import_of_a_file_that_still_has_a_checkpoint_policy_reaches_the_action(string member)
    {
        await using var app = await StartAsync();
        using var client = ClientOf(app);

        var answer = await client.PostAsync("/export-file-probe", Json(ImportBody(member)));

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        (await answer.Content.ReadAsStringAsync()).Should().Contain("Older export").And.NotContain("checkpointPolicyJson");
    }

    [Fact]
    public async Task An_import_of_a_file_with_another_unknown_member_is_refused_with_a_400_that_names_it()
    {
        await using var app = await StartAsync();
        using var client = ClientOf(app);

        var answer = await client.PostAsync("/export-file-probe", Json(ImportBody("\"isEnabled\":true")));

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await answer.Content.ReadAsStringAsync()).Should().Contain("isEnabled");
    }

    [Theory]
    [InlineData("\"checkpointPolicyJson\":null", HttpStatusCode.OK)]
    [InlineData("\"checkpointPolicyJson\":{\"Mode\":\"EveryBlock\"}", HttpStatusCode.OK)]
    [InlineData("\"isEnabled\":true", HttpStatusCode.BadRequest)]
    public async Task A_route_that_reads_the_export_file_itself_takes_the_same_members(string member, HttpStatusCode expected)
    {
        await using var app = await StartAsync();
        using var client = ClientOf(app);
        var file = "{\"schemaVersion\":\"1.0\",\"exportedAtUtc\":\"2026-05-01T00:00:00+00:00\",\"name\":\"Older export\"," + member + "}";

        var answer = await client.PostAsync("/export-file-route-probe", Json(file));

        answer.StatusCode.Should().Be(expected);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static HttpClient ClientOf(WebApplication app) =>
        new() { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.Services.AddReeveControllers()
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new Microsoft.AspNetCore.Mvc.ApplicationParts.AssemblyPart(typeof(ExportFileProbeController).Assembly));
            });
        var app = builder.Build();
        app.MapControllers();
        app.MapPost("/export-file-route-probe", (WorkflowExportDto export) => export.Name);
        await app.StartAsync();
        return app;
    }
}

[ApiController]
[Route("export-file-probe")]
public sealed class ExportFileProbeController : ControllerBase
{
    [HttpPost]
    public ActionResult<WorkflowExportDto> Import([FromBody] WorkflowImportRequest request) => request.Definition;
}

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

namespace Reeve.Api.Tests.Automations;

public sealed class WorkflowRequestUnmappedMemberTests
{
    private const string Definition = "{\"nodes\":[],\"edges\":[]}";

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task A_save_naming_folderId_is_refused_with_a_400_that_names_the_member(string method)
    {
        await using var host = await StartAsync();
        var body = $"{{\"name\":\"W\",\"definitionJson\":{JsonSerializer.Serialize(Definition)},\"folderId\":\"{Guid.NewGuid():D}\"}}";

        var answer = await Send(host, method, body);

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await answer.Content.ReadAsStringAsync()).Should().Contain("folderId");
        Recorder.Bound.Should().BeEmpty("a refused body reaches no action");
    }

    [Theory]
    [InlineData("POST", "\"hostMetadata\":{\"folderId\":\"{0}\",\"folderId\":\"{1}\"}")]
    [InlineData("PUT", "\"hostMetadata\":{\"folderId\":\"{0}\",\"folderId\":\"{1}\"}")]
    [InlineData("POST", "\"hostMetadata\":{\"folderId\":\"{0}\"},\"hostMetadata\":{\"folderId\":\"{1}\"}")]
    [InlineData("POST", "\"name\":\"Twice\"")]
    public async Task A_save_repeating_a_member_name_is_refused_with_a_400_not_resolved_to_the_last_value(string method, string repeated)
    {
        await using var host = await StartAsync();
        var repeatedMembers = repeated.Replace("{0}", Guid.NewGuid().ToString("D")).Replace("{1}", Guid.NewGuid().ToString("D"));
        var body = $"{{\"name\":\"W\",\"definitionJson\":{JsonSerializer.Serialize(Definition)},{repeatedMembers}}}";

        var answer = await Send(host, method, body);

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Recorder.Bound.Should().BeEmpty("a refused body reaches no action");
    }

    [Theory]
    [InlineData("POST", "5")]
    [InlineData("PUT", "{}")]
    [InlineData("POST", "[]")]
    [InlineData("PUT", "true")]
    public async Task A_save_whose_folderId_is_not_a_string_is_refused_with_a_400(string method, string value)
    {
        await using var host = await StartAsync();
        var body = $"{{\"name\":\"W\",\"definitionJson\":{JsonSerializer.Serialize(Definition)},\"hostMetadata\":{{\"folderId\":{value}}}}}";

        var answer = await Send(host, method, body);

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Recorder.Bound.Should().BeEmpty("a refused body reaches no action");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task A_save_naming_hostMetadata_binds_it_and_reaches_the_action(string method)
    {
        await using var host = await StartAsync();
        var folder = Guid.NewGuid().ToString("D");
        var body = $"{{\"name\":\"W\",\"definitionJson\":{JsonSerializer.Serialize(Definition)},\"hostMetadata\":{{\"folderId\":\"{folder}\"}}}}";

        var answer = await Send(host, method, body);

        answer.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Recorder.Bound.Should().ContainSingle().Which.Should().Be(folder);
    }

    private static Task<HttpResponseMessage> Send(Host host, string method, string body) =>
        host.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/unmapped-member-probe")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        });

    private static async Task<Host> StartAsync()
    {
        Recorder.Bound.Clear();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.Services.AddReeveControllers()
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new Microsoft.AspNetCore.Mvc.ApplicationParts.AssemblyPart(typeof(UnmappedMemberProbeController).Assembly));
            });
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Host(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }

    internal static class Recorder
    {
        public static System.Collections.Concurrent.ConcurrentQueue<string> Bound { get; } = new();
    }
}

[ApiController]
[Route("unmapped-member-probe")]
public sealed class UnmappedMemberProbeController : ControllerBase
{
    [HttpPost]
    public IActionResult Create([FromBody] CreateWorkflowRequest request) => Record(request.HostMetadata);

    [HttpPut]
    public IActionResult Update([FromBody] UpdateWorkflowRequest request) => Record(request.HostMetadata);

    private NoContentResult Record(IReadOnlyDictionary<string, string>? hostMetadata)
    {
        WorkflowRequestUnmappedMemberTests.Recorder.Bound.Enqueue(hostMetadata?["folderId"] ?? "none");
        return NoContent();
    }
}

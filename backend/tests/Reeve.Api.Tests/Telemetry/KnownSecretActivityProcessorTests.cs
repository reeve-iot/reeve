using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Telemetry;
using Reeve.Infrastructure.Observability;

namespace Reeve.Api.Tests.Telemetry;

[Collection(TracingCompositionCollection.Name)]
public sealed class KnownSecretActivityProcessorTests
{
    [Fact]
    public void Masks_span_attributes_and_status_description()
    {
        const string secret = "secret@value";
        var registry = new KnownSecretRegistry();
        registry.Register("api-key", secret);
        using var activity = new Activity("operation");
        activity.SetTag("plain", secret);
        activity.SetTag("url", "secret%40value");
        activity.SetTag("encoded", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)));
        activity.SetStatus(ActivityStatusCode.Error, $"failure {secret}");
        new KnownSecretActivityProcessor(registry).OnEnd(activity);

        activity.GetTagItem("plain").Should().Be("***");
        activity.GetTagItem("url").Should().Be("***");
        activity.GetTagItem("encoded").Should().Be("***");
        activity.StatusDescription.Should().Be("failure ***");
    }

    [Fact]
    public void Masks_string_arrays_and_other_enumerable_span_tag_values()
    {
        var registry = new KnownSecretRegistry();
        registry.Register("sensitive-value");
        using var activity = new Activity("operation");
        activity.SetTag("array", new[] { "safe", "sensitive-value" });
        activity.SetTag("list", new List<object?> { "sensitive-value", 42 });

        new KnownSecretActivityProcessor(registry).OnEnd(activity);

        activity.GetTagItem("array").Should().BeEquivalentTo(new[] { "safe", "***" });
        activity.GetTagItem("list").Should().BeEquivalentTo(new object?[] { "***", 42 });
    }

    [Fact]
    public void Production_exception_recorder_masks_before_the_event_is_added()
    {
        const string secret = "secret@value";
        var registry = new KnownSecretRegistry();
        registry.Register(secret);
        var services = new ServiceCollection();
        services.AddReeveTracing("http://collector:4318", enableRedisInstrumentation: false, registry);
        using var provider = services.BuildServiceProvider();
        _ = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToArray();
        using var source = new ActivitySource("Npgsql");
        using var activity = source.StartActivity("db.query");
        activity.Should().NotBeNull();
        activity!.AddException(new InvalidOperationException($"failure {secret}"));
        activity.Events.Should().ContainSingle("the recorder supplies the event and suppresses the unmasked fallback");
        activity.Events.Single().Tags.Select(tag => tag.Value?.ToString() ?? "")
            .Should().NotContain(value => value.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public void Drops_a_span_when_a_matching_event_tag_cannot_be_rewritten()
    {
        var registry = new KnownSecretRegistry();
        registry.Register("sensitive-value");
        using var activity = new Activity("operation");
        activity.ActivityTraceFlags |= ActivityTraceFlags.Recorded;
        var tags = new ActivityTagsCollection { { "detail", "sensitive-value" } };
        activity.AddEvent(new ActivityEvent("immutable", tags: tags));

        new KnownSecretActivityProcessor(registry).OnEnd(activity);

        activity.ActivityTraceFlags.Should().NotHaveFlag(ActivityTraceFlags.Recorded);
    }
}

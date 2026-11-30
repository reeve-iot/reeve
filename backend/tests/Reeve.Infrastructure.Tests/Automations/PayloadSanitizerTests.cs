using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class PayloadSanitizerTests
{
    private static JsonNode Parse(string? json)
    {
        json.Should().NotBeNull("the sanitizer must produce JSON for non-empty payloads");
        return JsonNode.Parse(json!)!;
    }

    [Fact]
    public void Returns_null_for_empty_payload()
    {
        PayloadSanitizer.SerializeAndSanitize(new Dictionary<string, object?>(), 100)
            .Should().BeNull();
    }

    [Theory]
    [InlineData("password")]
    [InlineData("token")]
    [InlineData("secret")]
    [InlineData("apikey")]
    [InlineData("api_key")]
    [InlineData("credential")]
    [InlineData("authorization")]
    [InlineData("privatekey")]
    [InlineData("private_key")]
    public void Masks_value_for_each_sensitive_key(string key)
    {
        var data = new Dictionary<string, object?> { [key] = "hunter2-do-not-leak" };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 100));

        result[key]!.GetValue<string>().Should().Be("***",
            $"a key '{key}' must be redacted so secrets never reach workflow debug logs");
        result.ToJsonString().Should().NotContain("hunter2");
    }

    [Theory]
    [InlineData("user_password")]
    [InlineData("MyAuthToken")]
    [InlineData("API_KEY_VALUE")]
    public void Masks_sensitive_key_as_case_insensitive_substring(string key)
    {
        var data = new Dictionary<string, object?> { [key] = "leak-me" };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 100));

        result[key]!.GetValue<string>().Should().Be("***");
    }

    [Fact]
    public void Passes_non_sensitive_value_through_unchanged()
    {
        var data = new Dictionary<string, object?> { ["message"] = "hello world" };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 100));

        result["message"]!.GetValue<string>().Should().Be("hello world");
    }

    [Fact]
    public void Preserves_explicit_null_value()
    {
        var data = new Dictionary<string, object?> { ["note"] = null };

        var json = PayloadSanitizer.SerializeAndSanitize(data, 100);

        json.Should().Contain("\"note\":null");
    }

    [Fact]
    public void Truncates_string_value_longer_than_limit()
    {
        var data = new Dictionary<string, object?> { ["body"] = new string('a', 50) };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 10));

        result["body"]!.GetValue<string>().Should().Be(new string('a', 10) + "...[truncated]");
    }

    [Fact]
    public void Does_not_truncate_string_value_at_exact_limit()
    {
        var data = new Dictionary<string, object?> { ["body"] = new string('a', 10) };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 10));

        result["body"]!.GetValue<string>().Should().Be(new string('a', 10));
    }

    [Fact]
    public void Keeps_small_non_string_value_intact()
    {
        var data = new Dictionary<string, object?> { ["arr"] = new[] { 1, 2, 3, 4, 5 } };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 10));

        result["arr"]!.AsArray().Count.Should().Be(5);
    }

    [Fact]
    public void Truncates_large_non_string_value_with_byte_count()
    {
        var data = new Dictionary<string, object?> { ["arr"] = Enumerable.Range(0, 100).ToArray() };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 10));

        result["arr"]!.GetValue<string>().Should().StartWith("...[truncated,").And.Contain("bytes]");
    }

    [Fact]
    public void Falls_back_to_marker_for_unserializable_value()
    {
        var data = new Dictionary<string, object?> { ["weird"] = typeof(string) };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 100));

        result["weird"]!.GetValue<string>().Should().Be("[unserializable]");
    }

    [Theory]
    [InlineData("X-Api-Key")]
    [InlineData("private-key")]
    [InlineData("Auth-Token")]
    [InlineData("api key")]
    public void Masks_sensitive_key_with_separators(string key)
    {
        var data = new Dictionary<string, object?> { [key] = "leak-me" };

        var result = Parse(PayloadSanitizer.SerializeAndSanitize(data, 100));

        result[key]!.GetValue<string>().Should().Be("***",
            $"'{key}' is a separated form of a sensitive key and must still be redacted");
    }
}

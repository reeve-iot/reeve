using AwesomeAssertions;
using Reeve.Application.Dashboard;

namespace Reeve.Application.Tests;

public sealed class DashboardUrlSchemeValidatorTests
{
    private static string LinkWidgetJson(string href)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(href);
        return $$"""{"widgets":[{"type":"link","href":{{escaped}}}]}""";
    }

    [Theory]
    [InlineData(0x09)]
    [InlineData(0x0A)]
    [InlineData(0x0D)]
    public void Rejects_control_char_embedded_in_scheme(int code)
    {
        var href = "java" + (char)code + "script:alert(1)";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(LinkWidgetJson(href));

        act.Should().Throw<ArgumentException>(
            because: "browsers strip TAB/LF/CR before scheme resolution, so the embedded-control bypass must be blocked");
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0x02)]
    [InlineData(0x0B)]
    [InlineData(0x1F)]
    public void Rejects_leading_C0_control_char_before_scheme(int code)
    {
        var href = (char)code + "javascript:alert(1)";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(LinkWidgetJson(href));

        act.Should().Throw<ArgumentException>(
            because: "browsers strip leading C0 control chars before scheme resolution, so this bypass must be blocked");
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("  javascript:alert(1)")]
    [InlineData("JavaScript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    public void Still_rejects_plain_dangerous_schemes(string href)
    {
        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(LinkWidgetJson(href));

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("https://example.com/page")]
    [InlineData("http://example.com/a?b=c")]
    [InlineData("/relative/path")]
    [InlineData("")]
    public void Allows_safe_urls(string href)
    {
        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(LinkWidgetJson(href));

        act.Should().NotThrow();
    }

    [Fact]
    public void Rejects_dangerous_url_even_when_type_is_not_a_string()
    {
        const string json = """{"widgets":[{"type":123,"href":"javascript:alert(1)"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: "a non-string widget type must not crash the validator nor let a javascript: URL through");
    }

    [Fact]
    public void Allows_safe_url_when_type_is_not_a_string()
    {
        const string json = """{"widgets":[{"type":123,"url":"https://example.com"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(because: "a non-string type must not throw InvalidOperationException");
    }

    [Fact]
    public void Malformed_type_widget_does_not_hide_a_later_widgets_dangerous_url()
    {
        const string json = """{"widgets":[{"type":123},{"type":"link","href":"javascript:alert(1)"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: "validation must continue past a malformed widget so the second widget's javascript: URL is caught");
    }

    [Theory]
    [InlineData("imageUrl")]
    [InlineData("backgroundUrl")]
    [InlineData("streamUrl")]
    [InlineData("feedUrl")]
    [InlineData("iframeUrl")]
    [InlineData("iconUrl")]
    [InlineData("thumbnailUrl")]
    [InlineData("src")]
    [InlineData("feedSrc")]
    public void Rejects_dangerous_scheme_on_unregistered_url_bearing_field(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"image",{{escaped}}:"javascript:alert(1)"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: $"field '{fieldName}' is a URL-bearing suffix and must be protected against XSS");
    }

    [Theory]
    [InlineData("imageUrl")]
    [InlineData("backgroundUrl")]
    [InlineData("src")]
    public void Allows_safe_https_url_on_url_bearing_field(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"image",{{escaped}}:"https://cdn.example.com/img.png"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(
            because: $"https URLs on field '{fieldName}' must be allowed");
    }

    [Theory]
    [InlineData("plural")]
    [InlineData("protocol")]
    [InlineData("title")]
    [InlineData("description")]
    public void Does_not_flag_non_url_field_as_url_bearing(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"text",{{escaped}}:"javascript:should-not-be-blocked"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(
            because: $"'{fieldName}' is not a URL-bearing field name and must not be scheme-checked");
    }

    [Theory]
    [InlineData("feedUri")]
    [InlineData("deepLink")]
    public void Rejects_dangerous_scheme_on_uri_and_link_suffix_fields(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"nav",{{escaped}}:"javascript:alert(1)"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: $"field '{fieldName}' ends with a URL-bearing camelCase suffix and must be protected");
    }

    [Theory]
    [InlineData("imageURL")]
    [InlineData("photoURL")]
    [InlineData("bgURL")]
    [InlineData("streamURL")]
    [InlineData("videoURI")]
    [InlineData("dataSRC")]
    [InlineData("iconHREF")]
    [InlineData("mapLINK")]
    public void Rejects_dangerous_scheme_on_all_caps_acronym_suffix_field(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"image",{{escaped}}:"javascript:alert(1)"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: $"field '{fieldName}' ends with an all-caps URL-bearing acronym suffix and must be protected");
    }

    [Theory]
    [InlineData("imageurl")]
    [InlineData("iconsrc")]
    [InlineData("weblink")]
    [InlineData("targeturi")]
    [InlineData("backgroundhref")]
    [InlineData("permalink")]
    [InlineData("hyperlink")]
    [InlineData("PERMALINK")]
    public void Rejects_dangerous_scheme_on_all_lowercase_compound_field(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"image",{{escaped}}:"javascript:alert(1)"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: $"field '{fieldName}' ends with a URL-bearing token and casing must not decide whether it is scanned");
    }

    [Theory]
    [InlineData("imageurl")]
    [InlineData("weblink")]
    public void Allows_safe_https_url_on_all_lowercase_compound_field(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"image",{{escaped}}:"https://cdn.example.com/img.png"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(because: "widening the name match must not start rejecting ordinary https values");
    }

    [Theory]
    [InlineData("imageURL")]
    [InlineData("streamURL")]
    public void Allows_safe_https_url_on_all_caps_acronym_suffix_field(string fieldName)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(fieldName);
        var json = $$"""{"widgets":[{"type":"image",{{escaped}}:"https://cdn.example.com/img.png"}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(because: $"https URLs on field '{fieldName}' must be allowed");
    }

    [Theory]
    [InlineData("""{"widgets":[{"type":"image","link":{"href":"javascript:alert(1)"}}]}""")]
    [InlineData("""{"widgets":[{"type":"image","imageUrl":{"href":"javascript:alert(1)"}}]}""")]
    [InlineData("""{"widgets":[{"type":"image","src":{"nested":{"imageUrl":"javascript:alert(1)"}}}]}""")]
    [InlineData("""{"widgets":[{"type":"image","link":[{"href":"vbscript:msgbox(1)"}]}]}""")]
    [InlineData("""{"url":{"deep":{"deeper":{"streamUrl":"data:text/html,<script>1</script>"}}}}""")]
    public void Rejects_dangerous_scheme_nested_under_url_named_container_key(string json)
    {
        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: "a dangerous URL scheme must be rejected however deeply it is nested, even under a URL-named key");
    }

    [Fact]
    public void Allows_safe_url_nested_under_url_named_container_key()
    {
        const string json = """{"widgets":[{"type":"image","link":{"href":"https://example.com/page"}}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(because: "safe https URLs nested under a URL-named key must still be allowed");
    }

    [Theory]
    [InlineData("""{"widgets":[{"type":"gallery","url":["javascript:alert(1)"]}]}""")]
    [InlineData("""{"widgets":[{"type":"gallery","imageUrl":["https://ok/a.png","javascript:alert(1)"]}]}""")]
    [InlineData("""{"widgets":[{"type":"player","streamUrl":["data:text/html,<script>alert(1)</script>"]}]}""")]
    [InlineData("""{"widgets":[{"type":"feed","imageURL":["vbscript:msgbox(1)"]}]}""")]
    [InlineData("""{"widgets":[{"type":"x","src":["https://ok",["vbscript:msgbox(1)"]]}]}""")]
    public void Rejects_dangerous_scheme_in_string_array_under_url_key(string json)
    {
        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: "every URL string element of a URL-bearing key's array (incl. nested arrays) must be scheme-checked");
    }

    [Fact]
    public void Allows_safe_url_string_array_under_url_key()
    {
        const string json = """{"widgets":[{"type":"gallery","imageUrl":["https://cdn.example.com/a.png","https://cdn.example.com/b.png"]}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(because: "an array of safe https URLs under a URL-bearing key must be allowed");
    }

    [Fact]
    public void Rejects_overly_deep_definition_that_would_skip_scheme_check()
    {
        var open = string.Concat(System.Linq.Enumerable.Repeat("{\"children\":[", 250));
        var close = string.Concat(System.Linq.Enumerable.Repeat("]}", 250));
        var json = open + "{\"type\":\"link\",\"href\":\"javascript:alert(1)\"}" + close;

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: "a definition too deep to fully scan must be rejected, not silently skipped past the scheme check");
    }

    [Fact]
    public void Rejects_malformed_json_definition()
    {
        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson("{ this is not valid json ");

        act.Should().Throw<ArgumentException>(
            because: "a definition we cannot parse cannot be certified safe and must not be silently accepted");
    }

    [Fact]
    public void Validates_safe_definition_nested_within_the_depth_cap()
    {
        var open = string.Concat(System.Linq.Enumerable.Repeat("{\"children\":[", 25));
        var close = string.Concat(System.Linq.Enumerable.Repeat("]}", 25));
        var json = open + "{\"type\":\"link\",\"href\":\"https://example.com/page\"}" + close;

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(because: "a reasonably-nested definition with safe URLs must still validate");
    }

    [Theory]
    [InlineData("""{"widgets":[{"type":"image","url":{"x":"javascript:alert(1)"}}]}""")]
    [InlineData("""{"widgets":[{"type":"image","imageURL":{"a":{"b":"javascript:alert(1)"}}}]}""")]
    [InlineData("""{"widgets":[{"type":"image","url":[{"noturl":"vbscript:msgbox(1)"}]}]}""")]
    [InlineData("""{"widgets":[{"type":"image","link":{"deep":{"deeper":{"x":"data:text/html,<script>1</script>"}}}}]}""")]
    public void Rejects_dangerous_scheme_at_non_url_leaf_inside_url_key_object(string json)
    {
        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().Throw<ArgumentException>(
            because: "every string reachable under a URL-bearing key is a candidate URL and must be scheme-checked");
    }

    [Fact]
    public void Allows_safe_object_under_url_named_key()
    {
        const string json = """{"widgets":[{"type":"image","url":{"primary":"https://cdn.example.com/a.png","fallback":"https://cdn.example.com/b.png"}}]}""";

        var act = () => DashboardUrlSchemeValidator.ValidateDefinitionJson(json);

        act.Should().NotThrow(because: "safe https values nested in an object under a URL-bearing key must pass");
    }
}

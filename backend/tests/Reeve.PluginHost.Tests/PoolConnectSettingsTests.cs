using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.PluginHost.Cluster;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed partial class PoolConnectSettingsTests
{
    private const string PoolIdVariable = "REEVE_POOL_ID";
    private const string UrlVariable = "REEVE_POOL_URL";
    private const string TokenVariable = "REEVE_POOL_TOKEN";
    private const string TokenFileVariable = "REEVE_POOL_TOKEN_FILE";
    private const string FilesDirectoryVariable = "REEVE_POOL_FILES_DIR";

    private readonly string token = NewToken();

    [Theory]
    [InlineData("garage")]
    [InlineData("garage\n")]
    [InlineData("Garage")]
    [InlineData("")]
    public void The_shape_an_operator_is_shown_decides_what_is_a_pool_id_as_the_rule_does(string id) =>
        PoolIdPattern().IsMatch(id).Should().Be(PoolConnectSettings.IsPoolId(id));

    [Fact]
    public void A_complete_environment_with_a_token_is_read()
    {
        var read = Read(Environment_(token: token));

        read.Error.Should().BeNull();
        read.Settings!.PoolId.Should().Be("garage");
        read.Settings.Url.Should().Be(new Uri("http://backend.example:8080/base"));
        (read.Settings.Token == token).Should().BeTrue("the token is read unchanged");
    }

    [Fact]
    public void A_files_directory_that_is_not_set_is_refused_by_the_name_of_the_variable_and_what_it_is_for()
    {
        var variables = Environment_(token: token);
        variables.Remove(FilesDirectoryVariable);

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(FilesDirectoryVariable).And.Contain("plugin files").And.NotContain(token);
    }

    [Fact]
    public void The_health_port_is_read_beside_the_silo_ports()
    {
        var read = Read(Environment_(token: token));

        read.Error.Should().BeNull();
        read.Settings!.Health.Port.Should().Be(8080);
    }

    [Fact]
    public void A_health_port_that_is_not_set_is_refused_by_the_name_of_its_variable()
    {
        var variables = Environment_(token: token);
        variables.Remove(PoolHealthSettings.PortVariable);

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(PoolHealthSettings.PortVariable).And.Contain("must be set").And.NotContain(token);
    }

    [Theory]
    [InlineData("11111")]
    [InlineData("30000")]
    public void A_health_port_that_a_silo_port_uses_is_refused(string port)
    {
        var variables = Environment_(token: token);
        variables[PoolHealthSettings.PortVariable] = port;

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(PoolHealthSettings.PortVariable).And.Contain(PoolSiloEndpointSettings.SiloPortVariable).And.Contain(PoolSiloEndpointSettings.GatewayPortVariable);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("health")]
    public void A_health_port_that_is_not_a_tcp_port_is_refused_by_the_name_of_its_variable(string port)
    {
        var variables = Environment_(token: token);
        variables[PoolHealthSettings.PortVariable] = port;

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(PoolHealthSettings.PortVariable);
    }

    [Fact]
    public void A_token_file_is_read_once_and_one_trailing_newline_is_stripped()
    {
        var reads = new List<string>();
        var variables = Environment_(tokenFile: "/run/secrets/pool-token");

        var read = Read(variables, path =>
        {
            reads.Add(path);
            return token + "\n";
        });

        read.Error.Should().BeNull();
        (read.Settings!.Token == token).Should().BeTrue("the token is read unchanged");
        reads.Should().Equal("/run/secrets/pool-token");
    }

    [Fact]
    public void A_carriage_return_before_the_trailing_newline_is_stripped_with_it()
    {
        var read = Read(Environment_(tokenFile: "/run/secrets/pool-token"), _ => token + "\r\n");

        (read.Settings!.Token == token).Should().BeTrue("the token is read unchanged");
    }

    [Fact]
    public void A_token_file_that_holds_a_second_newline_is_refused_by_the_name_of_the_file_variable()
    {
        var read = Read(Environment_(tokenFile: "/run/secrets/pool-token"), _ => token + "\n\n");

        read.Settings.Should().BeNull();
        read.Error!.Contains(token, StringComparison.Ordinal).Should().BeFalse("the refusal names the variable and no value");
        read.Error.Should().Contain(TokenFileVariable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n")]
    public void A_token_file_that_is_missing_or_empty_is_refused_by_the_name_of_the_file_variable(string? content)
    {
        var read = Read(Environment_(tokenFile: "/run/secrets/pool-token"), _ => content);

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(TokenFileVariable);
    }

    [Fact]
    public void Both_token_variables_are_refused()
    {
        var read = Read(Environment_(token: token, tokenFile: "/run/secrets/pool-token"), _ => token);

        read.Settings.Should().BeNull();
        read.Error!.Contains(token, StringComparison.Ordinal).Should().BeFalse("the refusal names the variables and no value");
        read.Error.Should().Contain(TokenVariable).And.Contain(TokenFileVariable);
    }

    [Fact]
    public void Neither_token_variable_is_refused()
    {
        var read = Read(Environment_());

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(TokenVariable).And.Contain(TokenFileVariable);
    }

    [Fact]
    public void An_empty_token_is_refused_by_the_name_of_the_token_variable()
    {
        var read = Read(Environment_(token: string.Empty));

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(TokenVariable);
    }

    [Theory]
    [InlineData("two words")]
    [InlineData("tab\there")]
    [InlineData("accenté")]
    [InlineData("line\nbreak")]
    public void A_token_that_cannot_travel_in_a_header_is_refused_without_its_value(string suffix)
    {
        var unusable = token + suffix;

        var read = Read(Environment_(token: unusable));

        read.Settings.Should().BeNull();
        (read.Error!.Contains(token, StringComparison.Ordinal) || read.Error.Contains(unusable, StringComparison.Ordinal)).Should().BeFalse("the refusal names the variable and no value");
        read.Error.Should().Contain(TokenVariable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Garage")]
    [InlineData("under_score")]
    [InlineData("garage\n")]
    [InlineData("-")]
    [InlineData("a-")]
    [InlineData("-a")]
    public void A_pool_id_that_is_missing_or_has_no_shape_is_refused_by_the_name_of_its_variable(string? poolId)
    {
        var variables = Environment_(token: token);
        variables.Remove(PoolIdVariable);
        if (poolId is not null)
        {
            variables[PoolIdVariable] = poolId;
        }

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error!.Contains(token, StringComparison.Ordinal).Should().BeFalse("the refusal names the variable and no value");
        read.Error.Should().Contain(PoolIdVariable);
    }

    [Fact]
    public void A_pool_id_of_sixty_four_characters_is_refused_and_one_of_sixty_three_is_read()
    {
        var long_ = Environment_(token: token);
        long_[PoolIdVariable] = new string('a', 64);
        var allowed = Environment_(token: token);
        allowed[PoolIdVariable] = new string('a', 63);

        Read(long_).Error.Should().Contain(PoolIdVariable);
        Read(allowed).Settings!.PoolId.Should().HaveLength(63);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("backend.example:8080")]
    [InlineData("/ws/pools")]
    [InlineData("ftp://backend.example")]
    [InlineData("tcp://backend.example:8080")]
    public void A_url_that_is_missing_relative_or_of_another_scheme_is_refused_by_the_name_of_its_variable(string? url)
    {
        var variables = Environment_(token: token);
        variables.Remove(UrlVariable);
        if (url is not null)
        {
            variables[UrlVariable] = url;
        }

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error!.Contains(token, StringComparison.Ordinal).Should().BeFalse("the refusal names the variable and no value");
        read.Error.Should().Contain(UrlVariable);
    }

    [Theory]
    [InlineData("ws://backend.example", "http")]
    [InlineData("wss://backend.example", "https")]
    [InlineData("http://backend.example", "http")]
    [InlineData("https://backend.example", "https")]
    public void The_four_schemes_are_read_as_http_or_https(string url, string read)
    {
        var variables = Environment_(token: token);
        variables[UrlVariable] = url;

        Read(variables).Settings!.Url.Scheme.Should().Be(read);
    }

    [Fact]
    public void The_settings_do_not_print_the_token()
    {
        var read = Read(Environment_(token: token));

        read.Settings!.ToString().Contains(token, StringComparison.Ordinal).Should().BeFalse("the settings print no secret");
    }

    [Fact]
    public void The_error_texts_for_a_set_token_do_not_contain_it()
    {
        var refusals = new List<string?>();
        foreach (var (variable, value) in new[] { (PoolIdVariable, "Bad_Id"), (UrlVariable, "not a url"), (TokenFileVariable, "/run/secrets/pool-token") })
        {
            var variables = Environment_(token: token);
            variables[variable] = value;
            refusals.Add(Read(variables, _ => token).Error);
        }

        refusals.Any(error => error is null || error.Contains(token, StringComparison.Ordinal)).Should().BeFalse("every refusal is a text without a secret");
    }

    private static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private static Dictionary<string, string> Environment_(string? token = null, string? tokenFile = null)
    {
        var variables = new Dictionary<string, string>
        {
            [PoolIdVariable] = "garage",
            [UrlVariable] = "ws://backend.example:8080/base",
            [FilesDirectoryVariable] = Path.GetFullPath("pool-files"),
            [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
            [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
            [PoolHealthSettings.PortVariable] = "8080",
        };
        if (token is not null)
        {
            variables[TokenVariable] = token;
        }

        if (tokenFile is not null)
        {
            variables[TokenFileVariable] = tokenFile;
        }

        return variables;
    }

    private static (PoolConnectSettings? Settings, string? Error) Read(Dictionary<string, string> variables, Func<string, string?>? readFile = null)
    {
        var read = PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), readFile ?? (_ => null), out var settings, out var error);
        read.Should().Be(settings is not null);
        return (settings, error);
    }

    [GeneratedRegex(PoolConnectSettings.PoolIdShape)]
    private static partial Regex PoolIdPattern();
}

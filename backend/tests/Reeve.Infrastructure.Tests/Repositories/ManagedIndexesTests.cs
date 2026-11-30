using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Repositories;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ManagedIndexesTests
{
    private static readonly RepositoryHostPolicy Policy = new(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["idx.example.org"] }));

    private static ManagedIndexOptions Index(string key = "acme", string url = "https://idx.example.org/index.json", string? token = null) =>
        new() { Key = key, Name = "Acme", Url = url, Token = token };

    private static IReadOnlyList<string> Validate(params ManagedIndexOptions[] indexes) =>
        ManagedIndexes.Validate(new ManagedIndexesOptions { Indexes = [.. indexes] }, Policy);

    [Fact]
    public void A_complete_declaration_passes_and_a_token_over_https_is_allowed()
    {
        Validate(Index(), Index("acme-two", token: "glpat-secret-value")).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Has Space")]
    [InlineData("-leading")]
    [InlineData("under_score")]
    public void A_key_that_is_not_a_slug_is_reported_with_its_position(string? key)
    {
        var problems = Validate(Index("ok"), Index(key!));

        problems.Should().ContainSingle().Which.Should().StartWith("Indexes:1:Key");
    }

    [Fact]
    public void A_key_declared_twice_is_reported_whatever_its_case()
    {
        Validate(Index("acme"), Index("ACME")).Should().ContainSingle().Which.Should().StartWith("Indexes:1:Key");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://idx.example.org/index.json")]
    [InlineData("https://user:pass@idx.example.org/index.json")]
    public void A_url_that_is_not_a_plain_http_or_https_address_is_reported(string url)
    {
        Validate(Index(url: url)).Should().ContainSingle().Which.Should().StartWith("Indexes:0:Url");
    }

    [Fact]
    public void A_token_on_a_plain_http_index_is_refused_as_an_api_write_would_be()
    {
        Validate(Index(url: "http://idx.example.org/index.json", token: "glpat-secret-value"))
            .Should().ContainSingle().Which.Should().Contain("https");
        Validate(Index(url: "http://idx.example.org/index.json")).Should().BeEmpty();
    }

    [Fact]
    public void A_host_outside_the_repository_allowlist_is_reported()
    {
        Validate(Index(url: "https://elsewhere.example.net/index.json")).Should().ContainSingle().Which.Should().Contain("AllowedHosts");
    }

    [Fact]
    public void A_validation_message_never_carries_the_token()
    {
        var problems = Validate(Index(url: "http://idx.example.org/index.json", token: "glpat-very-secret"), Index("acme"));

        problems.Should().NotBeEmpty().And.OnlyContain(problem => !problem.Contains("glpat-very-secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Defaults_fill_the_branch_the_priority_and_the_enabled_flag()
    {
        var index = ManagedIndexes.Build(new ManagedIndexesOptions { Indexes = [Index()] }).Indexes.Single();

        index.Branch.Should().Be("main");
        index.Priority.Should().Be(0);
        index.Enabled.Should().BeTrue();
        index.CredentialId.Should().BeNull();
    }

    [Fact]
    public void A_declared_token_gets_a_credential_of_its_own_that_the_row_id_does_not_share()
    {
        var index = ManagedIndexes.Build(new ManagedIndexesOptions { Indexes = [Index(token: "glpat-secret-value")] }).Indexes.Single();

        index.Token!.Value.Should().Be("glpat-secret-value");
        index.CredentialId.Should().NotBeNull().And.NotBe(index.Id);
        index.ToString().Should().NotContain("glpat-secret-value");
    }

    [Fact]
    public void The_official_index_without_a_token_uses_the_official_credential_and_with_one_its_own()
    {
        var withoutToken = ManagedIndexes.Build(new ManagedIndexesOptions { Indexes = [Index("official", SeedIds.OfficialIndexUrl)] }).Indexes.Single();
        var withToken = ManagedIndexes.Build(new ManagedIndexesOptions { Indexes = [Index("official", SeedIds.OfficialIndexUrl, "test-token")] }).Indexes.Single();

        withoutToken.CredentialId.Should().Be(SeedIds.OfficialIndexCredentialId);
        withToken.CredentialId.Should().NotBe(SeedIds.OfficialIndexCredentialId);
    }

    private static ManagedIndexOptions Declared(Action<ManagedIndexOptions> change)
    {
        var index = Index();
        change(index);
        return index;
    }

    [Theory]
    [InlineData(64, 0)]
    [InlineData(65, 1)]
    public void A_key_may_be_as_long_as_the_maximum_and_no_longer(int length, int problems)
    {
        var result = Validate(Index(new string('k', length)));

        result.Should().HaveCount(problems);
        result.Should().NotContain(problem => !problem.StartsWith("Indexes:0:Key", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("   ", 1)]
    [InlineData("n", 0)]
    public void A_name_is_required(string? name, int problems)
    {
        var result = Validate(Declared(index => index.Name = name));

        result.Should().HaveCount(problems);
        result.Should().NotContain(problem => !problem.StartsWith("Indexes:0:Name", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(201, 1)]
    public void A_name_may_be_as_long_as_the_maximum_and_no_longer(int length, int problems)
    {
        var result = Validate(Declared(index => index.Name = new string('n', length)));

        result.Should().HaveCount(problems);
        result.Should().NotContain(problem => !problem.StartsWith("Indexes:0:Name", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1000, 0)]
    [InlineData(1001, 1)]
    public void A_url_may_be_as_long_as_the_maximum_and_no_longer(int length, int problems)
    {
        const string prefix = "https://idx.example.org/";
        var result = Validate(Index(url: prefix + new string('a', length - prefix.Length)));

        result.Should().HaveCount(problems);
        result.Should().NotContain(problem => !problem.StartsWith("Indexes:0:Url", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("dev", 0)]
    [InlineData("", 1)]
    [InlineData("   ", 1)]
    public void A_branch_may_be_left_out_but_not_blank(string? branch, int problems)
    {
        var result = Validate(Declared(index => index.Branch = branch));

        result.Should().HaveCount(problems);
        result.Should().NotContain(problem => !problem.StartsWith("Indexes:0:Branch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(201, 1)]
    public void A_branch_may_be_as_long_as_the_maximum_and_no_longer(int length, int problems)
    {
        var result = Validate(Declared(index => index.Branch = new string('b', length)));

        result.Should().HaveCount(problems);
        result.Should().NotContain(problem => !problem.StartsWith("Indexes:0:Branch", StringComparison.Ordinal));
    }

    [Fact]
    public void A_blank_token_is_reported_at_its_position()
    {
        Validate(Declared(index => index.Token = "   ")).Should().ContainSingle().Which.Should().StartWith("Indexes:0:Token");
    }

    [Fact]
    public void A_refused_token_source_is_reported_as_it_was_given()
    {
        Validate(Declared(index => index.TokenRefusal = "Indexes:0:Token_FILE: unreadable")).Should().ContainSingle().Which.Should().Be("Indexes:0:Token_FILE: unreadable");
    }

    [Fact]
    public void The_declared_branch_priority_and_enabled_flag_reach_the_record_and_the_branch_is_trimmed()
    {
        var built = ManagedIndexes.Build(new ManagedIndexesOptions
        {
            Indexes = [Declared(index => { index.Branch = " dev "; index.Priority = 7; index.Enabled = false; })],
        }).Indexes.Single();

        built.Branch.Should().Be("dev");
        built.Priority.Should().Be(7);
        built.Enabled.Should().BeFalse();
    }

    [Fact]
    public void The_binding_validates_urls_against_the_hosts_the_configuration_allows()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Repositories:AllowedHosts:0"] = "idx.example.org" })
            .Build();

        var binding = ManagedIndexes.CreateBinding(configuration);

        binding.Validate(new ManagedIndexesOptions { Indexes = [Index()] }).Should().BeEmpty();
    }

    [Fact]
    public void The_binding_without_a_hosts_section_allows_the_default_hosts()
    {
        var binding = ManagedIndexes.CreateBinding(new ConfigurationBuilder().Build());

        binding.Validate(new ManagedIndexesOptions { Indexes = [Index(url: "https://github.com/acme/index.json")] }).Should().BeEmpty();
    }
}

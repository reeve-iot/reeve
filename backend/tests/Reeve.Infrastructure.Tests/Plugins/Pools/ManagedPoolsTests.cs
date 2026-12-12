using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class ManagedPoolsTests
{
    private static string TokenOf(char fill) => PoolTokens.Prefix + new string(fill, 43);

    private static ManagedPoolOptions Pool(
        string? id = "garage", string? name = "Garage", string? token = "", params string?[] types) =>
        new() { Id = id, Name = name, Token = token == "" ? TokenOf('a') : token, Types = [.. types] };

    private static IReadOnlyList<string> Validate(bool clustered, params ManagedPoolOptions[] pools) =>
        ManagedPools.Validate(new ManagedPoolsOptions { Pools = [.. pools] }, clustered);

    private static IReadOnlyList<string> Validate(params ManagedPoolOptions[] pools) => Validate(false, pools);

    private static void AssertNoTokenIn(IEnumerable<string> texts, params string[] tokens)
    {
        foreach (var token in tokens)
        {
            texts.Any(text => text.Contains(token, StringComparison.Ordinal)).Should().BeFalse("a problem never carries a token");
            texts.Any(text => text.Contains(PoolTokens.Hash(token), StringComparison.Ordinal)).Should().BeFalse("a problem never carries a hash");
        }
    }

    [Fact]
    public void A_valid_declaration_passes_and_builds_the_config_with_its_type_ids()
    {
        var options = new ManagedPoolsOptions
        {
            Pools =
            [
                Pool("garage", "Garage", TokenOf('a'), "acme-camera", "acme-lock"),
                Pool("attic", null, TokenOf('b')),
            ],
        };

        ManagedPools.Validate(options, clustered: false).Should().BeEmpty();
        var config = ManagedPools.Build(options);

        config.Pools.Select(pool => pool.Id).Should().Equal("garage", "attic");
        config.Pools.Select(pool => pool.Name).Should().Equal("Garage", "attic");
        config.Pools[0].Types.Should().Equal("acme-camera", "acme-lock");
        config.Pools[1].Types.Should().BeEmpty();
        (config.Pools[0].Token.Raw == TokenOf('a')).Should().BeTrue();
        (config.Pools[0].Token.Hash == PoolTokens.Hash(TokenOf('a'))).Should().BeTrue();
    }

    [Fact]
    public void A_declared_required_count_is_built_and_an_omitted_one_is_one()
    {
        var quiet = Pool("quiet");
        quiet.RequiredProcesses = 0;
        var options = new ManagedPoolsOptions { Pools = [quiet, Pool("garage", token: TokenOf('b'))] };

        ManagedPools.Validate(options, clustered: false).Should().BeEmpty();
        var config = ManagedPools.Build(options);

        config.Pools.Select(pool => pool.RequiredProcesses).Should().Equal(0, 1);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void A_declared_required_count_beyond_none_or_one_is_a_problem_naming_its_key(int count)
    {
        var pool = Pool();
        pool.RequiredProcesses = count;

        var problems = Validate(pool);

        problems.Should().ContainSingle().Which.Should().Contain("Pools:0:RequiredProcesses").And.Contain(PluginPool.RequiredProcessesRuleText);
    }

    [Fact]
    public void An_empty_declaration_is_valid_and_declares_no_pool()
    {
        Validate().Should().BeEmpty();
        ManagedPools.Build(new ManagedPoolsOptions()).Pools.Should().BeEmpty();
    }

    [Fact]
    public void The_config_prints_no_token_and_no_hash()
    {
        var token = TokenOf('c');
        var config = ManagedPools.Build(new ManagedPoolsOptions { Pools = [Pool("garage", "Garage", token, "acme-lock")] });

        var texts = new[] { config.ToString(), config.Pools[0].ToString(), config.Pools[0].Token.ToString() };

        AssertNoTokenIn(texts, token);
        texts[1].Should().Contain("garage");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Garage")]
    [InlineData("has space")]
    [InlineData("under_score")]
    public void An_id_that_is_not_a_pool_id_is_refused_by_its_index(string? id)
    {
        var problems = Validate(Pool("ok"), Pool(id, token: TokenOf('b')));

        problems.Should().ContainSingle().Which.Should().StartWith("Pools:1:Id");
    }

    [Fact]
    public void An_id_of_63_characters_is_valid_and_one_of_64_is_not()
    {
        Validate(Pool(new string('a', 63))).Should().BeEmpty();
        Validate(Pool(new string('a', 64))).Should().ContainSingle().Which.Should().StartWith("Pools:0:Id");
    }

    [Fact]
    public void The_default_id_is_refused_because_the_default_pool_has_no_declaration()
    {
        Validate(Pool("default")).Should().ContainSingle().Which.Should().StartWith("Pools:0:Id").And.Contain("default pool");
    }

    [Fact]
    public void An_id_declared_twice_is_refused_at_its_second_index()
    {
        Validate(Pool("garage"), Pool("garage", token: TokenOf('b')))
            .Should().ContainSingle().Which.Should().StartWith("Pools:1:Id").And.Contain("Pools:0:Id");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    public void A_name_outside_the_services_rule_is_refused_by_its_index(string name)
    {
        Validate(Pool("ok"), Pool("garage", name, TokenOf('b'))).Should().ContainSingle().Which.Should().StartWith("Pools:1:Name");
    }

    [Fact]
    public void A_name_may_be_as_long_as_the_service_allows_and_no_longer()
    {
        Validate(Pool(name: new string('n', PoolRequestRefusals.NameMaxLength))).Should().BeEmpty();
        Validate(Pool(name: new string('n', PoolRequestRefusals.NameMaxLength + 1))).Should().ContainSingle().Which.Should().StartWith("Pools:0:Name");
    }

    [Fact]
    public void A_pool_without_a_token_source_is_refused_by_its_index()
    {
        Validate(Pool("ok"), new ManagedPoolOptions { Id = "garage", Name = "Garage" })
            .Should().ContainSingle().Which.Should().StartWith("Pools:1:Token").And.Contain("Token_FILE");
    }

    [Theory]
    [InlineData("")]
    [InlineData("rpt_short")]
    [InlineData("tok_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("rpt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("rpt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+/")]
    public void A_token_that_is_not_a_pool_token_is_refused_by_its_index_without_the_value(string token)
    {
        var problems = Validate(Pool("ok"), new ManagedPoolOptions { Id = "garage", Name = "Garage", Token = token });

        problems.Should().ContainSingle().Which.Should().StartWith("Pools:1:Token");
        AssertNoTokenIn(problems, token.Length == 0 ? "no-token-to-find" : token);
    }

    [Fact]
    public void Two_pools_with_one_token_are_refused_at_the_second_index_without_the_token()
    {
        var token = TokenOf('d');

        var problems = Validate(Pool("garage", token: token), Pool("attic", token: token));

        problems.Should().ContainSingle().Which.Should().StartWith("Pools:1:Token").And.Contain("Pools:0");
        AssertNoTokenIn(problems, token);
    }

    [Fact]
    public void A_token_with_more_than_one_source_is_refused_by_its_entry_without_either_value()
    {
        var token = TokenOf('e');
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Managed:Pools:Pools:0:Id"] = "garage",
            ["Managed:Pools:Pools:0:Token"] = token,
            ["Managed:Pools:Pools:0:Token_FILE"] = "/run/secrets/garage",
        }).Build();

        var options = ManagedPools.Bind(configuration.GetSection("Managed:Pools"), new ManagedSecretBindings());
        var problems = ManagedPools.Validate(options, clustered: false);

        problems.Should().ContainSingle().Which.Should().Contain("more than one source");
        AssertNoTokenIn(problems, token);
    }

    [Fact]
    public void A_token_file_that_was_not_bound_at_start_is_refused_without_the_path_being_a_token()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Managed:Pools:Pools:0:Id"] = "garage",
            ["Managed:Pools:Pools:0:Token_FILE"] = "/run/secrets/garage",
        }).Build();

        var options = ManagedPools.Bind(configuration.GetSection("Managed:Pools"), new ManagedSecretBindings());

        ManagedPools.Validate(options, clustered: false).Should().ContainSingle().Which.Should().Contain("restart");
    }

    [Fact]
    public void A_token_file_bound_at_start_gives_the_pool_its_token()
    {
        var token = TokenOf('f');
        var bindings = new ManagedSecretBindings();
        bindings.Add(FeatureKeys.PluginPools, "garage", "Token", ManagedSecretForm.File, "/run/secrets/garage", token);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Managed:Pools:Pools:0:Id"] = "garage",
            ["Managed:Pools:Pools:0:Token_FILE"] = "/run/secrets/garage",
        }).Build();

        var options = ManagedPools.Bind(configuration.GetSection("Managed:Pools"), bindings);

        ManagedPools.Validate(options, clustered: false).Should().BeEmpty();
        (ManagedPools.Build(options).Pools.Single().Token.Raw == token).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_type_id_is_refused_by_its_position(string? type)
    {
        Validate(Pool("ok"), Pool("garage", token: TokenOf('b'), types: ["acme-lock", type]))
            .Should().ContainSingle().Which.Should().StartWith("Pools:1:Types:1");
    }

    [Fact]
    public void A_type_id_may_be_256_characters_and_no_longer()
    {
        Validate(Pool(types: new string('t', 256))).Should().BeEmpty();
        Validate(Pool(types: new string('t', 257))).Should().ContainSingle().Which.Should().StartWith("Pools:0:Types:0");
    }

    [Fact]
    public void A_type_id_that_is_not_canonical_is_refused_where_it_is_declared()
    {
        var problems = Validate(
            Pool("garage", token: TokenOf('a'), types: "Acme-Lock"),
            Pool("attic", token: TokenOf('b'), types: [" acme-lock "]));

        problems.Should().HaveCount(2);
        problems[0].Should().StartWith("Pools:0:Types:0 'Acme-Lock'").And.Contain("lower case");
        problems[1].Should().StartWith("Pools:1:Types:0 ' acme-lock '").And.Contain("whitespace");
    }

    [Fact]
    public void A_type_declared_twice_under_one_pool_is_refused_at_its_second_place()
    {
        Validate(Pool(types: ["acme-lock", "ACME-LOCK"])).Should().ContainSingle().Which.Should().StartWith("Pools:0:Types:1");
    }

    [Fact]
    public void Any_pool_on_a_clustered_host_is_refused_and_an_empty_declaration_is_not()
    {
        var problems = Validate(clustered: true, Pool());

        problems.Should().ContainSingle().Which.Should().Contain("clustered").And.Contain("Coordination:Clustered");
        Validate(clustered: true).Should().BeEmpty();
    }

    [Fact]
    public void A_pool_with_the_token_of_the_default_pool_is_refused_naming_its_entry_and_never_the_token()
    {
        var shared = TokenOf('s');

        var problems = ManagedPools.Validate(
            new ManagedPoolsOptions { Pools = [Pool("alpha", token: TokenOf('a')), Pool("garage", token: shared)] },
            clustered: false,
            defaultToken: shared);

        problems.Should().ContainSingle().Which.Should().Be(
            "Pools:1 has the token of Plugins:Pools:Default:Token, so give the default pool a token of its own");
        AssertNoTokenIn(problems, shared);
    }

    [Fact]
    public void A_pool_with_a_token_of_its_own_passes_beside_a_default_token()
    {
        ManagedPools.Validate(new ManagedPoolsOptions { Pools = [Pool()] }, clustered: false, defaultToken: TokenOf('s')).Should().BeEmpty();
    }

    [Fact]
    public void The_default_token_is_read_from_the_configuration_when_the_section_is_validated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Plugins:Pools:Default:Launch"] = "None",
            ["Plugins:Pools:Default:Token"] = TokenOf('a'),
        }).Build();
        var binding = ManagedPools.CreateBinding(configuration);

        binding.Validate(new ManagedPoolsOptions { Pools = [Pool(token: TokenOf('a'))] })
            .Should().ContainSingle().Which.Should().Contain("give the default pool a token of its own");
        binding.Validate(new ManagedPoolsOptions { Pools = [Pool(token: TokenOf('b'))] }).Should().BeEmpty();
    }

    [Fact]
    public void The_clustered_flag_is_read_from_the_configuration_when_the_section_is_validated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Coordination:Clustered"] = "true",
        }).Build();
        var binding = ManagedPools.CreateBinding(configuration);
        var options = new ManagedPoolsOptions { Pools = [Pool()] };

        binding.Validate(options).Should().ContainSingle().Which.Should().Contain("Coordination:Clustered");
        configuration["Coordination:Clustered"] = "false";
        binding.Validate(options).Should().BeEmpty();
        binding.ReadAtStartOnly.Should().BeTrue();
    }

    [Fact]
    public void A_malformed_clustered_flag_refuses_the_validation_as_the_binding_of_the_options_does()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Coordination:Clustered"] = "yes",
        }).Build();
        var binding = ManagedPools.CreateBinding(configuration);

        var act = () => binding.Validate(new ManagedPoolsOptions { Pools = [Pool()] });

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Every_problem_of_a_declaration_with_several_faults_names_its_entry_and_never_a_token()
    {
        var first = TokenOf('g');
        var problems = Validate(
            Pool("Bad Id", token: first),
            Pool("default", token: "rpt_short"),
            Pool("garage", "", first, "", "acme-lock"));

        problems.Should().HaveCountGreaterThan(3);
        problems.Should().OnlyContain(problem => problem.StartsWith("Pools:"));
        AssertNoTokenIn(problems, first, "rpt_short");
    }
}

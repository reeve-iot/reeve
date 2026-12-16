using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.DependencyInjection;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedCapabilitiesTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static readonly IReadOnlyList<CapabilitySwitch> Declared = typeof(CapabilitySwitches)
        .GetProperties(BindingFlags.Public | BindingFlags.Static)
        .Where(property => property.PropertyType == typeof(CapabilitySwitch))
        .Select(property => (CapabilitySwitch)property.GetValue(null)!)
        .ToArray();

    private static CapabilitySwitch Named(string name) => Declared.Single(capability => capability.Name == name);

    public static TheoryData<string, string, bool> SwitchValues()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var capability in Declared)
        {
            data.Add(capability.Name, "false", false);
            data.Add(capability.Name, "False", false);
            data.Add(capability.Name, "true", true);
        }

        return data;
    }

    public static TheoryData<string, string?> InvalidSwitchValues()
    {
        var data = new TheoryData<string, string?>();
        foreach (var capability in Declared)
        {
            data.Add(capability.Name, "off");
            data.Add(capability.Name, null);
            data.Add(capability.Name, "");
            data.Add(capability.Name, "  ");
        }

        return data;
    }

    [Fact]
    public void A_deployment_that_declares_no_capabilities_leaves_every_one_on_and_unmanaged()
    {
        var capabilities = DeploymentCapabilities.Read(Config(("Managed:Egress:Entries:0:Kind", "Host")));

        Declared.Should().NotBeEmpty().And.OnlyContain(capability => capabilities.IsOn(capability));
        capabilities.IsManaged.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(SwitchValues))]
    public void A_switch_is_what_the_section_says_and_a_switch_it_does_not_name_stays_on(string name, string value, bool expected)
    {
        var capability = Named(name);

        var capabilities = DeploymentCapabilities.Read(Config((capability.Setting, value)));

        capabilities.IsOn(capability).Should().Be(expected);
        Declared.Where(other => other != capability && !capabilities.IsOn(other)).Should().BeEmpty();
        capabilities.IsManaged.Should().BeTrue();
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public void A_section_that_is_a_scalar_stops_the_boot_instead_of_leaving_the_switches_on(string value)
    {
        var read = () => DeploymentCapabilities.Read(Config(("Managed:Capabilities", value)));

        read.Should().Throw<ManagedConfigurationException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_section_that_names_no_switch_keeps_every_switch_on_and_still_counts_as_declared(string? value)
    {
        var capabilities = DeploymentCapabilities.Read(Config(("Managed:Capabilities", value)));

        Declared.Should().NotBeEmpty().And.OnlyContain(capability => capabilities.IsOn(capability));
        capabilities.IsManaged.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(InvalidSwitchValues))]
    public void A_switch_with_no_value_or_a_value_that_is_no_boolean_stops_the_boot_and_is_named(string name, string? value)
    {
        var read = () => DeploymentCapabilities.Read(Config((Named(name).Setting, value)));

        read.Should().Throw<ManagedConfigurationException>()
            .Which.Reasons.Should().ContainSingle().Which.Should().Contain(name);
    }

    [Fact]
    public void A_misspelled_switch_stops_the_boot_and_names_the_key()
    {
        var read = () => DeploymentCapabilities.Read(Config(("Managed:Capabilities:CSharpScriptin", "false")));

        read.Should().Throw<ManagedConfigurationException>()
            .Which.Reasons.Should().ContainSingle().Which.Should().Contain("CSharpScriptin");
    }

    [Fact]
    public void A_switch_named_in_another_case_is_read_as_that_switch()
    {
        var capabilities = DeploymentCapabilities.Read(Config(("Managed:Capabilities:csharpscripting", "false")));

        capabilities.IsOn(CapabilitySwitches.CSharpScripting).Should().BeFalse();
    }

    [Fact]
    public void A_declared_section_makes_the_capabilities_feature_managed_and_an_undeclared_one_does_not()
    {
        ManagedFeaturesOf(Config(("Managed:Capabilities:CSharpScripting", "false"))).Should().Equal(FeatureKeys.Capabilities);
        ManagedFeaturesOf(Config(("Managed:Egress:Entries:0:Kind", "Host"))).Should().BeEmpty();
    }

    [Fact]
    public void The_services_see_the_same_answer_the_configuration_gave_at_composition()
    {
        var services = new ServiceCollection().AddSingleton(TimeProvider.System)
            .AddDeploymentCapabilities(Config(("Managed:Capabilities:CSharpScripting", "false")));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IDeploymentCapabilities>().IsOn(CapabilitySwitches.CSharpScripting).Should().BeFalse();
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void The_script_plugin_registers_its_block_only_when_the_deployment_declared_scripting_on(string value, bool scriptBlockExpected)
    {
        var services = new ServiceCollection().AddSingleton(TimeProvider.System).AddLogging()
            .AddSingleton<ReeveWorkflow.Abstractions.IWorkflowBlockRegistration, Reeve.Infrastructure.Automations.BuiltInWorkflowBlocks>()
            .AddDeploymentCapabilities(Config(("Managed:Capabilities:CSharpScripting", value)))
            .AddWorkflowBlockRegistry();
        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<Reeve.Infrastructure.Automations.WorkflowBlockRegistry>();

        var replaced = registry.ReplaceOwnedBlocks(
            Reeve.Infrastructure.Automations.WorkflowScriptingSwitch.ScriptPluginTypeId, [new ScriptPluginBlockFactory()]);

        (registry.Find("CSharpScript") is not null).Should().Be(scriptBlockExpected);
        replaced.Refused.Contains("CSharpScript").Should().Be(!scriptBlockExpected);
    }

    private static IReadOnlyCollection<string> ManagedFeaturesOf(IConfiguration configuration)
    {
        var services = new ServiceCollection().AddSingleton(TimeProvider.System).AddDeploymentCapabilities(configuration);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IManagedFeatures>().Keys;
    }

    [Fact]
    public void A_switch_declared_differently_after_the_start_is_reported_as_what_applies_at_the_next_restart()
    {
        var configuration = Config(("Managed:Capabilities:CSharpScripting", "true"));
        using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).AddDeploymentCapabilities(configuration).BuildServiceProvider();
        var declared = provider.GetRequiredService<IDeclaredCapabilities>();
        declared.AfterRestart.Should().BeNull();

        configuration["Managed:Capabilities:CSharpScripting"] = "false";

        provider.GetRequiredService<IDeploymentCapabilities>().IsOn(CapabilitySwitches.CSharpScripting).Should().BeTrue();
        declared.AfterRestart.Should().NotBeNull();
        declared.AfterRestart!.IsOn(CapabilitySwitches.CSharpScripting).Should().BeFalse();
        Declared.Where(capability => capability != CapabilitySwitches.CSharpScripting)
            .Should().NotBeEmpty().And.OnlyContain(capability => declared.AfterRestart.IsOn(capability));
    }

    [Fact]
    public void A_section_removed_after_the_start_turns_every_switch_back_on_at_the_next_restart()
    {
        var directory = new ReplaceableSource(new() { ["Managed:Capabilities:PluginInstall"] = "false" });
        var configuration = new ConfigurationBuilder().Add(directory).Build();
        using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).AddDeploymentCapabilities(configuration).BuildServiceProvider();

        directory.Replace(new() { ["Managed:Egress:Entries:0:Kind"] = "Host" });

        var afterRestart = provider.GetRequiredService<IDeclaredCapabilities>().AfterRestart;
        afterRestart.Should().NotBeNull();
        Declared.Should().NotBeEmpty().And.OnlyContain(capability => afterRestart!.IsOn(capability));
    }

    [Theory]
    [InlineData("False")]
    [InlineData("off")]
    public void A_change_that_keeps_every_switch_or_does_not_parse_is_not_reported_as_waiting(string value)
    {
        var configuration = Config(("Managed:Capabilities:CSharpScripting", "false"));
        using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).AddDeploymentCapabilities(configuration).BuildServiceProvider();

        configuration["Managed:Capabilities:CSharpScripting"] = value;

        provider.GetRequiredService<IDeclaredCapabilities>().AfterRestart.Should().BeNull();
    }

    [Fact]
    public void A_section_added_after_the_start_is_reported_with_the_switches_it_turns_off()
    {
        var directory = new ReplaceableSource(new() { ["Managed:Egress:Entries:0:Kind"] = "Host" });
        var configuration = new ConfigurationBuilder().Add(directory).Build();
        using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).AddDeploymentCapabilities(configuration).BuildServiceProvider();

        directory.Replace(new() { ["Managed:Egress:Entries:0:Kind"] = "Host", ["Managed:Capabilities:CSharpScripting"] = "false" });

        provider.GetRequiredService<IDeploymentCapabilities>().IsManaged.Should().BeFalse();
        var afterRestart = provider.GetRequiredService<IDeclaredCapabilities>().AfterRestart;
        afterRestart.Should().NotBeNull();
        afterRestart!.IsOn(CapabilitySwitches.CSharpScripting).Should().BeFalse();
    }

    private sealed class ReplaceableSource(Dictionary<string, string?> initial) : ConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public override void Load() => Data = new Dictionary<string, string?>(initial, StringComparer.OrdinalIgnoreCase);

        public void Replace(Dictionary<string, string?> values)
        {
            Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
            OnReload();
        }
    }
}

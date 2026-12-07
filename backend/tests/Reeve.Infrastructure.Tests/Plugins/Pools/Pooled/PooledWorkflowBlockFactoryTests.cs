using Reeve.PluginPackaging.Loading;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledWorkflowBlockFactoryTests : IDisposable
{
    private const string EchoId = "pool-fixture.echo";

    private readonly PooledPartsRig rig = new();

    public void Dispose() => rig.Dispose();

    [Fact]
    public void A_pooled_factory_answers_every_member_from_its_descriptor()
    {
        var root = rig.StageInstallRoot("PluginForPool", "PluginForPool.dll", PooledPartsRig.FixtureTypeId);
        var manifest = InstalledPluginManifest.ScanInstallRoot(root).Single();
        var assemblyPath = Path.Combine(manifest.DirectoryPath, "PluginForPool.dll");
        var owner = new PooledPartsOwner(manifest.PluginTypeId, assemblyPath, manifest.Version, manifest.Permissions, PooledPartsRig.NoParts);
        var context = new PluginLoadContext(assemblyPath, "block-parity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var declared = context.LoadFromAssemblyPath(assemblyPath).GetTypes()
                .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IWorkflowBlockRegistration).IsAssignableFrom(type))
                .SelectMany(type => ((IWorkflowBlockRegistration)Activator.CreateInstance(type)!).GetWorkflowBlockFactories())
                .Single(block => block.BlockTypeId == EchoId);

            var pooled = new PooledWorkflowBlockFactory(owner, PooledPartsRig.FixtureBlock(EchoId));

            AssertSameMembers(pooled, declared, declared.Source ?? PluginBlockSource.Of(manifest.PluginTypeId, manifest.Version));
            pooled.OwnerPluginTypeId.Should().Be(manifest.PluginTypeId);
            pooled.RequestedFallback.Codes.Should().Equal(manifest.Permissions.Codes);
            pooled.RequestedFallback.Hosts.Should().Equal(manifest.Permissions.Hosts);
            pooled.RequestedFallback.DeviceTypeNames.Should().Equal(manifest.Permissions.DeviceTypeNames);
            pooled.RequestedFallback.RequiredCodes.Should().Equal(manifest.Permissions.RequiredCodes);
            pooled.RequestedFallback.Hosts.Should().NotBeEmpty();
        }
        finally
        {
            context.Retire();
        }
    }

    [Fact]
    public void A_pooled_factory_answers_no_metadata_member_out_of_the_interfaces_own_defaults()
    {
        var declared = typeof(PooledWorkflowBlockFactory)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(member => member.Name)
            .ToHashSet(StringComparer.Ordinal);

        var missing = typeof(IWorkflowBlockFactory)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(member => member.MemberType is System.Reflection.MemberTypes.Property or System.Reflection.MemberTypes.Method)
            .Select(member => member is System.Reflection.PropertyInfo property ? property.Name : member.Name)
            .Where(name => !name.StartsWith("get_", StringComparison.Ordinal) && !name.StartsWith("set_", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Where(name => !declared.Contains(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        missing.Should().BeEmpty("each of these is answered by the interface's default for every pooled block, whatever the block itself says");
    }

    [Fact]
    public void A_descriptor_without_a_source_answers_the_owner_and_its_version()
    {
        var owner = rig.Owner(version: "3.1.0");
        var descriptor = PooledPartsRig.FixtureBlock(EchoId) with { Source = null };

        new PooledWorkflowBlockFactory(owner, descriptor).Source.Should().Be(PluginBlockSource.Of(owner.PluginTypeId, "3.1.0"));
    }

    [Fact]
    public void A_descriptor_with_every_member_set_answers_each_of_them()
    {
        var owner = rig.Owner();
        var descriptor = PooledPartsRig.FixtureBlock("pool-fixture.described-only");

        var pooled = new PooledWorkflowBlockFactory(owner, descriptor);

        pooled.HasDynamicPorts.Should().BeTrue();
        pooled.SupportsDeclaredOutputs.Should().BeTrue();
        pooled.DeclaredOutputsCollect.Should().BeTrue();
        pooled.OnlyDrivesItsSubCanvases.Should().BeTrue();
        pooled.CanSuspend.Should().BeTrue();
        pooled.IsPrivileged.Should().BeTrue();
        pooled.IsIdempotent.Should().BeTrue();
        pooled.PortsAreResolvedElsewhere.Should().BeTrue();
        pooled.RunsWorkflowFrom.Should().Be("Workflow");
        pooled.Source.Should().Be("pool-fixture-source");
        pooled.SubCanvasNames.Should().Equal("Body");
        pooled.GetSubCanvasInputs("Body").Single().Name.Should().Be("Entry");
        pooled.GetSubCanvasOutputs("Body").Single().Name.Should().Be("Exit");
        pooled.TypeParameters.Single().Name.Should().Be("T");
        pooled.TypeParameters.Single().Constraints.Should().Equal("Comparable");
        pooled.Inputs.Single(port => port.Name == "Filter").ScopeVariables.Single().Name.Should().Be("item");
        pooled.Inputs.Single(port => port.Name == "Headers").SecretValues.Should().BeTrue();
        pooled.Inputs.Single(port => port.Name == "Mode").AllowedValues.Should().Equal("One", "Two");
        pooled.ConfigurationSchema.Single().Type.Should().Be(ConfigFieldType.Int);
    }

    [Fact]
    public void A_port_type_the_parser_rejects_is_named_with_its_port()
    {
        var descriptor = PooledPartsRig.FixtureBlock(EchoId);
        var broken = descriptor with { Inputs = [descriptor.Inputs[0] with { Type = "Collection<" }] };

        var act = () => new PooledWorkflowBlockFactory(rig.Owner(), broken);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'Text'").And.Contain("Collection<");
    }

    [Fact]
    public void A_port_type_text_that_the_pool_sent_long_is_cut_in_the_exception()
    {
        var descriptor = PooledPartsRig.FixtureBlock(EchoId);
        var longText = new string('z', PoolCallLimits.MaxErrorMessageLength * 2);
        var broken = descriptor with { Inputs = [descriptor.Inputs[0] with { Name = "Port" + longText, Type = "Collection<" + longText }] };

        var act = () => new PooledWorkflowBlockFactory(rig.Owner(), broken);

        act.Should().Throw<InvalidOperationException>().Which.Message.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength);
    }

    private static IEnumerable<string> Shapes(IEnumerable<BlockPortDefinition> ports) =>
        ports.Select(port =>
            $"{port.Name}/{port.DisplayName}/{port.Type.Name}/{port.IsRequired}/{string.Join('|', port.AllowedValues ?? [])}"
            + $"/{string.Join('|', port.ScopeVariables.Select(variable => variable.Name + ":" + variable.Type))}/{port.SecretValues}");

    private static IEnumerable<string> Shapes(IEnumerable<BlockConfigFieldDefinition> fields) =>
        fields.Select(field =>
            $"{field.Name}/{field.Label}/{field.Type}/{field.Required}/{field.DefaultValue}/{field.Description}/{string.Join('|', field.AllowedValues ?? [])}");

    private static void AssertSameMembers(IWorkflowBlockFactory actual, IWorkflowBlockFactory expected, string? expectedSource)
    {
        actual.BlockTypeId.Should().Be(expected.BlockTypeId);
        actual.DisplayName.Should().Be(expected.DisplayName);
        actual.Description.Should().Be(expected.Description);
        actual.Category.Should().Be(expected.Category);
        Shapes(actual.Inputs).Should().Equal(Shapes(expected.Inputs));
        Shapes(actual.Outputs).Should().Equal(Shapes(expected.Outputs));
        Shapes(actual.ConfigurationSchema).Should().Equal(Shapes(expected.ConfigurationSchema));
        actual.HasDynamicPorts.Should().Be(expected.HasDynamicPorts);
        actual.SupportsDeclaredOutputs.Should().Be(expected.SupportsDeclaredOutputs);
        actual.DeclaredOutputsCollect.Should().Be(expected.DeclaredOutputsCollect);
        actual.TypeParameters.Select(parameter => $"{parameter.Name}:{string.Join('|', parameter.Constraints)}")
            .Should().Equal(expected.TypeParameters.Select(parameter => $"{parameter.Name}:{string.Join('|', parameter.Constraints)}"));
        actual.SubCanvasNames.Should().BeEquivalentTo(expected.SubCanvasNames);
        actual.IsIdempotent.Should().Be(expected.IsIdempotent);
        actual.OnlyDrivesItsSubCanvases.Should().Be(expected.OnlyDrivesItsSubCanvases);
        actual.CanSuspend.Should().Be(expected.CanSuspend);
        actual.IsPrivileged.Should().Be(expected.IsPrivileged);
        actual.Source.Should().Be(expectedSource);
        actual.PortsAreResolvedElsewhere.Should().Be(expected.PortsAreResolvedElsewhere);
        actual.RunsWorkflowFrom.Should().Be(expected.RunsWorkflowFrom);
    }
}

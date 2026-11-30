using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class BlockConfigPortParityTests
{
    private static readonly Dictionary<string, string> PortsWithoutAConfigField = new(StringComparer.Ordinal)
    {
        ["GetDevices.Room"] = "needs a room picker, not free text",
        ["GetDevices.DeviceType"] = "needs an enum select fed by the port's AllowedValues",
        ["HttpRequest.Headers"] = "a Collection<String> of field lines; the library took its field away and no field type holds a list",
        ["SetProperty.Target"] = "a Property<$T> object has no field type; the editor's target picker writes a literal mapping",
        ["SetProperty.Value"] = "a $T value has no field type; its literal is a literal mapping",
        ["GetProperty.Target"] = "a Property<$T> object has no field type; the editor's target picker writes a literal mapping",
        ["WaitForProperty.Target"] = "a Property<$T> object has no field type; the editor's target picker writes a literal mapping",
    };

    public static TheoryData<Type> AllBuiltInFactories()
    {
        var data = new TheoryData<Type>();
        foreach (var type in typeof(GetDevicesBlockFactory).Assembly
            .GetTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false }
                        && typeof(IWorkflowBlockFactory).IsAssignableFrom(t)
                        && t.GetConstructor(Type.EmptyTypes) != null)
            .OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            data.Add(type);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllBuiltInFactories))]
    public void ConfigField_sharedNameWithInputPort_mustNotBeRequired(Type factoryType)
    {
        var factory = (IWorkflowBlockFactory)Activator.CreateInstance(factoryType)!;

        var inputPortNames = factory.Inputs
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var violations = factory.ConfigurationSchema
            .Where(f => inputPortNames.Contains(f.Name) && f.Required)
            .Select(f => f.Name)
            .ToList();

        violations.Should().BeEmpty(
            because: $"Config fields in {factoryType.Name} that duplicate an input port " +
                     $"name must be Required=false — the port carries the value via edge mapping; " +
                     $"requiring it as a config field too causes spurious validation errors. " +
                     $"Offending field(s): {string.Join(", ", violations)}");
    }

    [Theory]
    [MemberData(nameof(AllBuiltInFactories))]
    public void EveryInputPort_hasAConfigField_orAnArguedExemption(Type factoryType)
    {
        var factory = (IWorkflowBlockFactory)Activator.CreateInstance(factoryType)!;
        if (factory.HasDynamicPorts) return;

        var configuredNames = factory.ConfigurationSchema
            .Select(f => f.Name)
            .ToHashSet(StringComparer.Ordinal);

        var unreachable = factory.Inputs
            .Select(p => p.Name)
            .Where(name => !configuredNames.Contains(name))
            .Where(name => !PortsWithoutAConfigField.ContainsKey($"{factory.BlockTypeId}.{name}"))
            .ToList();

        unreachable.Should().BeEmpty(
            because: $"An input port of {factory.BlockTypeId} with no config field of the same name can only be " +
                     $"fed by a wire: the editor renders panel fields from ConfigurationSchema, so no literal and " +
                     $"no expression can reach it. Add the field (Required: false) or an argued exemption. " +
                     $"Offending port(s): {string.Join(", ", unreachable)}");
    }
}

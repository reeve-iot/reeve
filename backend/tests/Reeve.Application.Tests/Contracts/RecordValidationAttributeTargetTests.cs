using System.ComponentModel.DataAnnotations;
using System.Reflection;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Validation;

namespace Reeve.Application.Tests.Contracts;

public sealed class RecordValidationAttributeTargetTests
{
    [Fact]
    public void No_model_bound_record_carries_validation_metadata_on_a_primary_constructor_property()
    {
        var offenders = Offenders(ModelBoundContractTypes())
            .Select(x => $"{x.Type.Name}.{x.Property} [{x.Attribute.Name}]")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        offenders.Should().BeEmpty(
            "MVC throws InvalidOperationException from ThrowIfRecordTypeHasValidationOnProperties() when a "
            + "record property carries validation metadata and is also a primary-constructor parameter, so "
            + "these would 500 on the first request. Declare the attribute WITHOUT the [property:] target — the "
            + "published OpenAPI bounds are supplied by RecordParameterValidationSchemaFilter, not by the "
            + "attribute target. Offenders: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Offender_detector_is_not_a_rubber_stamp()
    {
        ModelBoundContractTypes().Should().HaveCountGreaterThan(
            50, "the scan must actually reach the model-bound contract surface");

        ContractTypes().Select(t => t.Assembly.GetName().Name).Distinct().Should().Contain(
            ["Reeve.Contracts", "Reeve.Api.Contracts", "Reeve.Workloads.Abstractions", "ReeveWorkflow.Abstractions"],
            "every assembly that declares contracts is scanned");

        ModelBoundContractTypes().Should().Contain(typeof(ReeveWorkflow.Abstractions.WorkflowExportDto));

        Offenders([typeof(TargetedProbe)]).Should().ContainSingle()
            .Which.Attribute.Should().Be<MaxLengthAttribute>();

        Offenders([typeof(BareProbe)]).Should().BeEmpty("the bare form is the required form");
        Offenders([typeof(PlainProbe)]).Should().BeEmpty();

        Offenders([typeof(InitOnlyProbe)]).Should().BeEmpty(
            "only a property that is ALSO a primary-constructor parameter trips the MVC guard");

        Offenders([typeof(UpdateUserLocationRequest)]).Should().BeEmpty();
    }

    [Fact]
    public void The_bare_form_lands_on_the_parameter_and_the_targeted_form_lands_on_the_property()
    {
        typeof(BareProbe).GetProperty(nameof(BareProbe.Value))!
            .GetCustomAttributes<MaxLengthAttribute>(inherit: true).Should().BeEmpty();
        typeof(BareProbe).GetConstructors().Single().GetParameters().Single()
            .GetCustomAttributes<MaxLengthAttribute>(inherit: true).Should().ContainSingle();

        typeof(TargetedProbe).GetProperty(nameof(TargetedProbe.Value))!
            .GetCustomAttributes<MaxLengthAttribute>(inherit: true).Should().ContainSingle();
        typeof(TargetedProbe).GetConstructors().Single().GetParameters().Single()
            .GetCustomAttributes<MaxLengthAttribute>(inherit: true).Should().BeEmpty();
    }

    private sealed record BareProbe([MaxLength(10)] string Value);

    private sealed record TargetedProbe([property: MaxLength(10)] string Value);

    private sealed record PlainProbe(string Value);

    private sealed record InitOnlyProbe(string Other)
    {
        [MaxLength(10)]
        public string? Value { get; init; }
    }

    private static List<(Type Type, string Property, Type Attribute)> Offenders(IEnumerable<Type> types)
    {
        var found = new List<(Type, string, Type)>();

        foreach (var type in types)
        {
            var parameterNames = type
                .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .Where(c => c.GetParameters() is not [{ } only] || only.ParameterType != type)
                .SelectMany(c => c.GetParameters())
                .Select(p => p.Name)
                .Where(n => n is not null)
                .ToHashSet(StringComparer.Ordinal);

            if (parameterNames.Count == 0)
            {
                continue;
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!parameterNames.Contains(property.Name))
                {
                    continue;
                }

                foreach (var attribute in property.GetCustomAttributes(inherit: true)
                             .Select(a => a.GetType())
                             .Where(a => typeof(ValidationAttribute).IsAssignableFrom(a))
                             .Distinct())
                {
                    found.Add((type, property.Name, attribute));
                }
            }
        }

        return found;
    }

    private static List<Type> ModelBoundContractTypes()
    {
        var visited = new HashSet<Type>();
        var queue = new Queue<Type>(ContractTypes().Where(t =>
            t.Name.EndsWith("Request", StringComparison.Ordinal)
            || t.Name.EndsWith("Command", StringComparison.Ordinal)));

        while (queue.Count > 0)
        {
            var type = queue.Dequeue();
            if (!visited.Add(type))
            {
                continue;
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (var nested in Reachable(property.PropertyType).Where(t => !visited.Contains(t)))
                {
                    queue.Enqueue(nested);
                }
            }
        }

        return [.. visited];
    }

    private static IEnumerable<Type> Reachable(Type type)
    {
        if (type.IsArray && type.GetElementType() is { } element && IsContractType(element))
        {
            yield return element;
        }

        foreach (var iface in new[] { type }.Concat(type.GetInterfaces()).Where(i => i.IsGenericType))
        {
            var definition = iface.GetGenericTypeDefinition();
            var arguments = iface.GetGenericArguments();

            if (definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(IDictionary<,>))
            {
                if (IsContractType(arguments[1]))
                {
                    yield return arguments[1];
                }
            }
            else if (definition == typeof(IReadOnlyCollection<>) || definition == typeof(IReadOnlyList<>)
                     || definition == typeof(IEnumerable<>) || definition == typeof(ICollection<>)
                     || definition == typeof(IList<>) || definition == typeof(List<>))
            {
                if (IsContractType(arguments[0]))
                {
                    yield return arguments[0];
                }
            }
        }

        if (IsContractType(type))
        {
            yield return type;
        }
    }

    private static bool IsContractType(Type type)
        => type.IsClass
           && !type.IsAbstract
           && ContractAssemblies.IsContractNamespace(type.Namespace);

    private static IEnumerable<Type> ContractTypes()
        => ContractAssemblies.PublicContractTypes();
}

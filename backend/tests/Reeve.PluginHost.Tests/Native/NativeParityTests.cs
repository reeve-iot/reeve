using System.Reflection;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.PluginHost.Tests.Native;

public sealed class NativeParityTests
{
    [Fact]
    public void Every_member_a_plugin_can_use_or_implement_has_an_operation_or_an_excuse()
    {
        var known = NativeContractMap.Operations.Keys.Concat(NativeContractMap.Excused.Keys).ToHashSet();

        var missing = Members()
            .Where(member => !known.Contains(member.Id) && !NativeContractMap.ExcusedInterfaces.ContainsKey(member.Interface))
            .Select(member => member.Id);

        string.Join(Environment.NewLine, missing).Should().BeEmpty();
    }

    [Fact]
    public void Every_mapped_or_excused_member_exists()
    {
        var members = Members().ToList();

        NativeContractMap.Operations.Keys.Concat(NativeContractMap.Excused.Keys).Should().BeSubsetOf(members.Select(member => member.Id));
        NativeContractMap.ExcusedInterfaces.Keys.Should().BeSubsetOf(members.Select(member => member.Interface));
    }

    [Fact]
    public void Every_operation_of_the_contract_answers_for_a_member()
    {
        NativeContractMap.Operations.Values.SelectMany(names => names).Concat(NativeContractMap.OperationsWithoutAMember).Distinct()
            .Should().BeEquivalentTo(NativeOperations.All.Select(operation => operation.Name));
    }

    private static IEnumerable<(string Interface, string Id)> Members() =>
        from contract in new[] { typeof(IReevePlugin).Assembly, typeof(IWorkflowBlockPlugin).Assembly }.SelectMany(assembly => assembly.GetExportedTypes())
        where contract.IsInterface
        from member in contract.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        where member is not MethodInfo { IsSpecialName: true }
        select (contract.Name, $"{contract.Name}.{Describe(member)}");

    private static string Describe(MemberInfo member) =>
        member is MethodInfo method
            ? $"{method.Name}({string.Join(", ", method.GetParameters().Select(parameter => parameter.ParameterType).Where(type => type != typeof(CancellationToken)).Select(NameOf))})"
            : member.Name;

    private static string NameOf(Type type) =>
        type.IsGenericType
            ? $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(NameOf))}>"
            : type.Name;
}

namespace Reeve.ContractsCodegen.Zod;

internal static class ContractAreas
{
    public static IReadOnlyList<ContractArea> All() =>
        typeof(ContractAreas).Assembly.GetTypes()
            .Where(type => type is { IsAbstract: false, IsClass: true } && type.IsSubclassOf(typeof(ContractArea)))
            .Select(type => (ContractArea)Activator.CreateInstance(type)!)
            .ToList();
}

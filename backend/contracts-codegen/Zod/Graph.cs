namespace Reeve.ContractsCodegen.Zod;

internal sealed class Graph
{
    private readonly Registry registry;
    private readonly Dictionary<MemberKey, TsExpr> memberExprs = [];
    private readonly HashSet<MemberKey> usedBindings = [];

    private Graph(Registry registry)
    {
        this.registry = registry;
        Analysis = new TypeAnalysis(registry.HandWritten);
    }

    public TypeAnalysis Analysis { get; }

    public Dictionary<Type, Node> Nodes { get; } = [];

    public HashSet<(string Area, Type Attribute)> UsedIgnores { get; } = [];

    public static Graph Build(IReadOnlyList<AreaBuilder> builders, Registry registry)
    {
        var graph = new Graph(registry);
        var rootOwners = new Dictionary<Type, string>();
        foreach (var builder in builders)
        {
            foreach (var (type, _) in builder.Roots)
            {
                if (registry.HandWritten.ContainsKey(type))
                {
                    throw new ContractsCodegenException($"{type.Name} is a root of '{builder.Name}' and also has a hand-written schema");
                }

                if (rootOwners.TryGetValue(type, out var owner) && owner != builder.Name)
                {
                    throw new ContractsCodegenException($"{type.Name} is a root of both '{owner}' and '{builder.Name}'");
                }

                rootOwners[type] = builder.Name;
            }
        }

        foreach (var builder in builders)
        {
            foreach (var (type, direction) in builder.Roots)
            {
                if (graph.Analysis.Classify(type, type.Name) is not RefExpr)
                {
                    throw new ContractsCodegenException($"the root {type.Name} of '{builder.Name}' must be a record, a class or an enum");
                }

                graph.Visit(type, direction, builder.Name, rootOwners);
            }
        }

        graph.AssignNames();
        graph.CheckRegistrations();
        graph.CheckModuleCycles(builders);
        return graph;
    }

    public TsExpr MemberExpr(Type type, MemberShape member) => memberExprs[new MemberKey(type, member.ClrName)];

    public IReadOnlyList<MemberOverride> OverridesOf(Type type, string member) =>
        registry.Overrides.TryGetValue(new MemberKey(type, member), out var list) ? list : [];

    public static IEnumerable<Type> Refs(TsExpr expr) => expr switch
    {
        RefExpr r => [r.Type],
        ArrayExpr a => Refs(a.Element),
        RecordExpr r => r.Key is null ? Refs(r.Value) : Refs(r.Key).Concat(Refs(r.Value)),
        NullableExpr n => Refs(n.Inner),
        _ => [],
    };

    private void Visit(Type type, ContractDirections direction, string area, IReadOnlyDictionary<Type, string> rootOwners)
    {
        if (registry.HandWritten.ContainsKey(type))
        {
            return;
        }

        if (Nodes.TryGetValue(type, out var existing))
        {
            if ((existing.Direction & direction) == direction)
            {
                return;
            }

            existing.Direction |= direction;
        }
        else
        {
            var kind = type.IsEnum ? NodeKind.Enum : NodeKind.Object;
            existing = Nodes[type] = new Node(type, kind, rootOwners.GetValueOrDefault(type) ?? area) { Direction = direction };
        }

        if (existing.Kind != NodeKind.Object)
        {
            return;
        }

        foreach (var member in Analysis.Members(type))
        {
            var key = new MemberKey(type, member.ClrName);
            var expr = BoundMemberExpr(type, key, member);
            foreach (var referenced in Refs(expr))
            {
                VisitReferenced(key, referenced, direction, existing.Owner, rootOwners);
            }
        }
    }

    private TsExpr BoundMemberExpr(Type type, MemberKey key, MemberShape member)
    {
        if (!memberExprs.TryGetValue(key, out var expr))
        {
            expr = memberExprs[key] = registry.Bindings.TryGetValue(key, out var constants)
                ? Bind(member.Expr, constants, $"{type.Name}.{member.ClrName}")
                : member.Expr;
            if (registry.Bindings.ContainsKey(key))
            {
                usedBindings.Add(key);
            }
        }

        return expr;
    }

    private void VisitReferenced(
        MemberKey key, Type referenced, ContractDirections direction, string area, IReadOnlyDictionary<Type, string> rootOwners)
    {
        if (registry.Bindings.TryGetValue(key, out var bound) && bound == referenced)
        {
            VisitConstants(bound, direction, area);
        }
        else
        {
            Visit(referenced, direction, area, rootOwners);
        }
    }

    private void VisitConstants(Type constants, ContractDirections direction, string area)
    {
        if (Nodes.TryGetValue(constants, out var existing))
        {
            existing.Direction |= direction;
            return;
        }

        TypeAnalysis.ConstantValues(constants);
        Nodes[constants] = new Node(constants, NodeKind.Constants, area) { Direction = direction };
    }

    private static TsExpr Bind(TsExpr expr, Type constants, string where)
    {
        var replaced = false;
        var result = Replace(expr);
        return replaced ? result : throw new ContractsCodegenException($"{where} is bound to {constants.Name} but holds no string");

        TsExpr Replace(TsExpr current)
        {
            switch (current)
            {
                case PrimitiveExpr { Kind: PrimitiveKind.String }:
                    replaced = true;
                    return new RefExpr(constants);
                case ArrayExpr a:
                    return new ArrayExpr(Replace(a.Element));
                case RecordExpr r:
                    return r with { Value = Replace(r.Value) };
                case NullableExpr n:
                    return new NullableExpr(Replace(n.Inner));
                default:
                    return current;
            }
        }
    }

    private void AssignNames()
    {
        foreach (var node in Nodes.Values)
        {
            if (registry.Renames.TryGetValue(node.Type, out var renamed))
            {
                node.Name = renamed;
                continue;
            }

            if (node.Type.IsGenericType)
            {
                throw new ContractsCodegenException($"{node.Type.Name} is generic: register a Rename for it in its area");
            }

            var name = node.Type.Name;
            node.Name = name.Length > 3 && name.EndsWith("Dto", StringComparison.Ordinal) ? name[..^3] : name;
        }

        foreach (var clash in Nodes.Values.GroupBy(node => node.Name, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            var types = string.Join(" and ", clash.Select(node => node.Type.FullName).Order(StringComparer.Ordinal));
            throw new ContractsCodegenException($"{types} both map to {clash.Key}: Rename one of them in its area");
        }

        if (Nodes.Values.FirstOrDefault(node => ZodGenerator.IsReservedSchemaName(node.SchemaName)) is { } reserved)
        {
            throw new ContractsCodegenException($"{reserved.Type.FullName} maps to {reserved.SchemaName}, a primitives export: Rename it");
        }
    }

    private void CheckRegistrations()
    {
        foreach (var type in registry.Renames.Keys.Where(type => !Nodes.ContainsKey(type)))
        {
            throw new ContractsCodegenException($"the rename of {type.FullName} is unused: no area reaches the type");
        }

        foreach (var type in registry.HandWritten.Keys.Where(type => !Analysis.UsedHandWritten.Contains(type)))
        {
            throw new ContractsCodegenException($"the hand-written schema for {type.FullName} is unused: no area reaches the type");
        }

        foreach (var key in registry.Bindings.Keys.Where(key => !usedBindings.Contains(key)))
        {
            throw new ContractsCodegenException($"the binding of {key.Type.Name}.{key.Member} is unused: no generated type has that member");
        }

        foreach (var (key, overrides) in registry.Overrides)
        {
            var where = $"{key.Type.Name}.{key.Member}";
            if (!Nodes.TryGetValue(key.Type, out var node) || node.Kind != NodeKind.Object)
            {
                throw new ContractsCodegenException($"the override on {where} is unused: no area generates {key.Type.Name}");
            }

            var member = Analysis.Members(key.Type).FirstOrDefault(member => member.ClrName == key.Member)
                ?? throw new ContractsCodegenException($"the override on {where} is unused: {key.Type.Name} has no JSON member {key.Member}");
            var expr = MemberExpr(key.Type, member);
            foreach (var memberOverride in overrides)
            {
                CheckOverride(memberOverride, overrides, expr, where);
            }
        }
    }

    private void CheckOverride(MemberOverride memberOverride, IReadOnlyList<MemberOverride> all, TsExpr expr, string where)
    {
        var inner = expr is NullableExpr nullable ? nullable.Inner : expr;
        switch (memberOverride.Tolerance)
        {
            case MemberTolerance.LooseEnum when inner is not RefExpr { Type: var target }
                || !Nodes.TryGetValue(target, out var targetNode) || targetNode.Kind == NodeKind.Object
                || (targetNode.Kind == NodeKind.Enum && Analysis.EnumKindOf(target) == EnumKind.Numeric):
                throw new ContractsCodegenException($"{where}: LooseEnum needs a string enum or a bound string member");
            case MemberTolerance.Default when all.Any(other => other.Tolerance == MemberTolerance.Optional):
                throw new ContractsCodegenException($"{where}: Default already makes the member optional; drop Optional");
            case MemberTolerance.Default when memberOverride.Value is null && expr is not NullableExpr:
                throw new ContractsCodegenException($"{where}: a null default needs a nullable member");
            case MemberTolerance.Default when memberOverride.Value is EmptyCollection && inner is not (ArrayExpr or RecordExpr):
                throw new ContractsCodegenException($"{where}: an empty default needs a collection or dictionary member");
            case MemberTolerance.Default when memberOverride.Value is not (null or string or bool or int or long or double or EmptyCollection):
                throw new ContractsCodegenException($"{where}: a default must be a string, a number, a bool, null or an empty collection");
        }
    }

    private void CheckModuleCycles(IReadOnlyList<AreaBuilder> builders)
    {
        var edges = ModuleEdges(builders);
        var done = new HashSet<string>();
        var path = new List<string>();
        foreach (var area in edges.Keys.Order(StringComparer.Ordinal))
        {
            WalkModules(area, edges, done, path);
        }
    }

    private Dictionary<string, SortedSet<string>> ModuleEdges(IReadOnlyList<AreaBuilder> builders)
    {
        var edges = builders.ToDictionary(builder => builder.Name, _ => new SortedSet<string>(StringComparer.Ordinal));
        foreach (var node in Nodes.Values.Where(node => node.Kind == NodeKind.Object))
        {
            foreach (var member in Analysis.Members(node.Type))
            {
                foreach (var referenced in Refs(MemberExpr(node.Type, member)))
                {
                    if (Nodes.TryGetValue(referenced, out var target) && target.Owner != node.Owner)
                    {
                        edges[node.Owner].Add(target.Owner);
                    }
                }
            }
        }

        return edges;
    }

    private static void WalkModules(
        string area, Dictionary<string, SortedSet<string>> edges, HashSet<string> done, List<string> path)
    {
        if (done.Contains(area))
        {
            return;
        }

        if (path.Contains(area))
        {
            var cycle = path.Skip(path.IndexOf(area)).Append(area);
            throw new ContractsCodegenException($"the generated modules form an import cycle: {string.Join(" -> ", cycle)}; register the shared types as roots of one area");
        }

        path.Add(area);
        foreach (var next in edges[area])
        {
            WalkModules(next, edges, done, path);
        }

        path.RemoveAt(path.Count - 1);
        done.Add(area);
    }
}

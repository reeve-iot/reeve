using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Reeve.Contracts.Validation;

namespace Reeve.ContractsCodegen.Zod;

internal sealed partial class ModuleWriter(AreaBuilder area, Graph graph, Registry registry)
{
    private readonly SortedSet<string> primitives = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, SortedSet<string>> imports = new(StringComparer.Ordinal);
    private readonly HashSet<Type> declared = [];

    public string Write()
    {
        var owned = graph.Nodes.Values.Where(node => node.Owner == area.Name).OrderBy(node => node.Name, StringComparer.Ordinal).ToList();
        var ordered = new List<Node>();
        var visiting = new HashSet<Type>();
        foreach (var node in owned)
        {
            Order(node, ordered, visiting);
        }

        var declarations = new List<string>();
        foreach (var node in ordered)
        {
            declarations.Add(node.Kind switch
            {
                NodeKind.Object => ObjectDeclaration(node),
                NodeKind.Enum => EnumDeclaration(node),
                _ => ConstantsDeclaration(node),
            });
            declared.Add(node.Type);
        }

        var sb = new StringBuilder(ZodGenerator.Banner());
        sb.Append('\n');
        sb.Append("import { z } from 'zod'\n");
        if (primitives.Count > 0)
        {
            sb.Append($"import {{ {string.Join(", ", primitives)} }} from './{ZodGenerator.PrimitivesModule}'\n");
        }

        foreach (var (module, names) in imports.OrderBy(pair => pair.Key.StartsWith("../", StringComparison.Ordinal)).ThenBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var sorted = names.OrderBy(name => name.StartsWith("type ", StringComparison.Ordinal) ? name[5..] : name, StringComparer.Ordinal);
            sb.Append($"import {{ {string.Join(", ", sorted)} }} from '{module}'\n");
        }

        foreach (var declaration in declarations)
        {
            sb.Append('\n');
            sb.Append(declaration);
        }

        return sb.ToString();
    }

    private void Order(Node node, List<Node> ordered, HashSet<Type> visiting)
    {
        if (ordered.Contains(node) || !visiting.Add(node.Type))
        {
            return;
        }

        if (node.Kind == NodeKind.Object)
        {
            foreach (var member in graph.Analysis.Members(node.Type))
            {
                foreach (var referenced in Graph.Refs(graph.MemberExpr(node.Type, member)))
                {
                    if (graph.Nodes.TryGetValue(referenced, out var target) && target.Owner == area.Name)
                    {
                        Order(target, ordered, visiting);
                    }
                }
            }
        }

        ordered.Add(node);
    }

    private string ObjectDeclaration(Node node)
    {
        var members = graph.Analysis.Members(node.Type);
        var sb = new StringBuilder();
        if (members.Count == 0)
        {
            sb.Append($"export const {node.SchemaName} = z.object({{}})\n");
        }
        else
        {
            sb.Append($"export const {node.SchemaName} = z.object({{\n");
            foreach (var member in members)
            {
                var (code, deferred) = MemberCode(node, member);
                var key = PropertyKey(member.JsonName);
                sb.Append(deferred ? $"  get {key}() {{\n    return {code}\n  }},\n" : $"  {key}: {code},\n");
            }

            sb.Append("})\n");
        }

        sb.Append($"export type {node.Name} = z.infer<typeof {node.SchemaName}>\n");
        return sb.ToString();
    }

    private (string Code, bool Deferred) MemberCode(Node node, MemberShape member)
    {
        var where = $"{node.Type.Name}.{member.ClrName}";
        var expr = graph.MemberExpr(node.Type, member);
        var overrides = graph.OverridesOf(node.Type, member.ClrName);
        var deferred = Graph.Refs(expr).Any(type => graph.Nodes.TryGetValue(type, out var target) && target.Owner == area.Name && !declared.Contains(type));
        var nullable = expr is NullableExpr;
        var inner = expr is NullableExpr wrapped ? wrapped.Inner : expr;
        var requestOnly = node.Direction == ContractDirection.Request;
        var bounds = requestOnly ? ReadBounds(node, member, inner, where) : Bounds.None;

        var code = overrides.Any(o => o.Tolerance == MemberTolerance.LooseEnum)
            ? $"z.custom<{TypeName(((RefExpr)inner).Type)} | (string & {{}})>((value) => typeof value === 'string')"
            : Code(inner);
        code += bounds.Suffix;
        if (nullable && !bounds.Required)
        {
            code += ".nullable()";
        }

        if (IsOptional(member, requestOnly, bounds, nullable) || overrides.Any(o => o.Tolerance == MemberTolerance.Optional))
        {
            code += ".optional()";
        }

        if (overrides.FirstOrDefault(o => o.Tolerance == MemberTolerance.Default) is { } fallback)
        {
            code += DefaultSuffix(fallback, inner);
        }

        return (code, deferred);
    }

    private static bool IsOptional(MemberShape member, bool requestOnly, Bounds bounds, bool nullable) =>
        requestOnly
            ? member.Ignore == IgnoreKind.WhenReading
                || (!member.IsRequired && !bounds.Required && (nullable || !member.HasParameter || member.ParameterHasDefault))
            : member.Ignore == IgnoreKind.WhenWriting;

    private static string DefaultSuffix(MemberOverride fallback, TsExpr inner) =>
        fallback.Value is EmptyCollection
            ? (inner is RecordExpr ? ".default({})" : ".default([])")
            : $".default({Literal(fallback.Value)})";

    private string Code(TsExpr expr) => expr switch
    {
        PrimitiveExpr p => Primitive(p),
        UnknownExpr => "z.unknown()",
        RefExpr r => Reference(r.Type),
        ArrayExpr a => $"z.array({Code(a.Element)})",
        RecordExpr r => $"z.record({(r.Key is null ? "z.string()" : Code(r.Key))}, {Code(r.Value)})",
        NullableExpr { Inner: UnknownExpr } => "z.unknown()",
        NullableExpr n => Code(n.Inner) + ".nullable()",
        _ => throw new InvalidOperationException(expr.GetType().Name),
    };

    private string Primitive(PrimitiveExpr primitive)
    {
        if (primitive.Import is not null)
        {
            primitives.Add(primitive.Import);
        }

        return primitive.Code;
    }

    private string Reference(Type type)
    {
        if (registry.HandWritten.TryGetValue(type, out var handWritten))
        {
            Import(handWritten.Module, handWritten.SchemaExport);
            return handWritten.SchemaExport;
        }

        var node = graph.Nodes[type];
        if (node.Owner != area.Name)
        {
            Import($"./{node.Owner}", node.SchemaName);
        }

        return node.SchemaName;
    }

    private string TypeName(Type type)
    {
        var node = graph.Nodes[type];
        if (node.Owner != area.Name)
        {
            Import($"./{node.Owner}", $"type {node.Name}");
        }

        return node.Name;
    }

    private void Import(string module, string name)
    {
        if (!imports.TryGetValue(module, out var names))
        {
            imports[module] = names = new SortedSet<string>(StringComparer.Ordinal);
        }

        names.Add(name);
    }

    private string EnumDeclaration(Node node)
    {
        var kind = graph.Analysis.EnumKindOf(node.Type);
        var names = TypeAnalysis.WireNames(node.Type, kind);
        switch (kind)
        {
            case EnumKind.String:
                return $"export const {node.SchemaName} = z.enum([{string.Join(", ", names.Select(Quote))}])\n" +
                    $"export type {node.Name} = z.infer<typeof {node.SchemaName}>\n";
            case EnumKind.Tolerant:
                var values = $"{node.SchemaName[..^"Schema".Length]}Values";
                return $"export const {values} = [{string.Join(", ", names.Select(Quote))}] as const\n" +
                    $"export type {node.Name} = (typeof {values})[number]\n" +
                    $"export const {node.SchemaName} = z.custom<{node.Name} | (string & {{}})>((value) => typeof value === 'string')\n";
            default:
                var fields = TypeAnalysis.EnumFields(node.Type)
                    .Select(field => (field.Name, Value: Convert.ToInt64(field.GetRawConstantValue(), CultureInfo.InvariantCulture)))
                    .ToList();
                var map = string.Join(", ", fields.Select(field => $"{field.Name}: {field.Value}"));
                var literals = string.Join(", ", fields.Select(field => field.Value).Distinct());
                return $"export const {node.Name} = {{ {map} }} as const\n" +
                    $"export const {node.SchemaName} = z.literal([{literals}])\n" +
                    $"export type {node.Name} = z.infer<typeof {node.SchemaName}>\n";
        }
    }

    private static string ConstantsDeclaration(Node node) =>
        $"export const {node.SchemaName} = z.enum([{string.Join(", ", TypeAnalysis.ConstantValues(node.Type).Select(Quote))}])\n" +
        $"export type {node.Name} = z.infer<typeof {node.SchemaName}>\n";

    private Bounds ReadBounds(Node node, MemberShape member, TsExpr inner, string where)
    {
        var bounds = new Bounds();
        var isString = inner is PrimitiveExpr { Kind: PrimitiveKind.String };
        var isBoundString = inner is RefExpr { Type: var target } && graph.Nodes.TryGetValue(target, out var targetNode)
            && targetNode.Kind == NodeKind.Constants;
        var isArray = inner is ArrayExpr;
        var isNumber = inner is PrimitiveExpr { Kind: PrimitiveKind.Integer or PrimitiveKind.Number };
        var attributes = member.AttributeSources
            .SelectMany(source => source.GetCustomAttributes(typeof(ValidationAttribute), inherit: true))
            .Cast<ValidationAttribute>();

        var shape = new MemberShapeFlags(isString, isBoundString, isArray, isNumber);
        foreach (var attribute in attributes)
        {
            ApplyAttribute(attribute, bounds, node, shape, where);
        }

        if (isBoundString)
        {
            bounds.ClearStringChecks();
        }

        if (bounds.NotBlank)
        {
            bounds.Refines.Add("isNotBlank");
        }

        foreach (var refine in bounds.Refines)
        {
            primitives.Add(refine);
        }

        return bounds;
    }

    private readonly record struct MemberShapeFlags(bool IsString, bool IsBoundString, bool IsArray, bool IsNumber);

    private static void Need(bool fits, string name, string where, string what)
    {
        if (!fits)
        {
            throw new ContractsCodegenException($"{where}: [{name}] needs {what}");
        }
    }

    private void ApplyAttribute(ValidationAttribute attribute, Bounds bounds, Node node, MemberShapeFlags shape, string where)
    {
        var name = attribute.GetType().Name.Replace("Attribute", "", StringComparison.Ordinal);
        var isString = shape.IsString;
        var isBoundString = shape.IsBoundString;
        var isArray = shape.IsArray;
        switch (attribute)
        {
            case RequiredAttribute required:
                bounds.Required = true;
                bounds.NotBlank |= isString && !required.AllowEmptyStrings;
                break;
            case StringLengthAttribute length:
                Need(isString || isBoundString, name, where, "a string member");
                bounds.String(length.MinimumLength, length.MaximumLength);
                break;
            case MinLengthAttribute minimum:
                Need(isString || isBoundString || isArray, name, where, "a string or collection member");
                if (isArray) bounds.Items(minimum.Length, null); else bounds.String(minimum.Length, null);
                break;
            case MaxLengthAttribute maximum:
                Need(isString || isBoundString || isArray, name, where, "a string or collection member");
                ApplyMaxLength(bounds, maximum, isArray);
                break;
            case MaxItemsAttribute items:
                Need(isArray, name, where, "a collection member");
                bounds.Items(0, items.Count);
                break;
            case RangeAttribute range:
                Need(shape.IsNumber, name, where, "a number member");
                bounds.Range(range, where);
                break;
            case RegularExpressionAttribute regex:
                Need(isString || isBoundString, name, where, "a string member");
                bounds.Patterns.Add(RegexLiteral(regex.Pattern, where));
                break;
            case NoControlCharactersAttribute control:
                Need(isString || isBoundString, name, where, "a string member");
                bounds.Refines.Add(control.AllowLineBreaks ? "hasNoControlCharactersExceptLineBreaks" : "hasNoControlCharacters");
                break;
            default:
                IgnoreOrReject(attribute, node, name, where);
                break;
        }
    }

    private static void ApplyMaxLength(Bounds bounds, MaxLengthAttribute maximum, bool isArray)
    {
        int? max = maximum.Length < 0 ? null : maximum.Length;
        if (isArray) bounds.Items(0, max); else bounds.String(0, max);
    }

    private void IgnoreOrReject(ValidationAttribute attribute, Node node, string name, string where)
    {
        if (!area.IgnoredValidation.ContainsKey(attribute.GetType()) || node.Owner != area.Name)
        {
            throw new ContractsCodegenException(
                $"{where}: [{name}] has no zod mapping; map it in the generator or IgnoreValidation<{attribute.GetType().Name}>(reason) in '{node.Owner}'");
        }

        graph.UsedIgnores.Add((area.Name, attribute.GetType()));
    }

    private static string RegexLiteral(string pattern, string where)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c is '\n' or '\r')
            {
                throw new ContractsCodegenException($"{where}: a [RegularExpression] with a line break has no zod mapping");
            }

            if (c == '\\' && i + 1 < pattern.Length)
            {
                sb.Append(c).Append(pattern[++i]);
            }
            else
            {
                sb.Append(c == '/' ? "\\/" : c.ToString());
            }
        }

        return $"/^(?:{sb})?$/";
    }

    private static string PropertyKey(string name) => IdentifierPattern().IsMatch(name) ? name : Quote(name);

    private static string Quote(string value) =>
        "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal) + "'";

    private static string Literal(object? value) => value switch
    {
        null => "null",
        string s => Quote(s),
        bool b => b ? "true" : "false",
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException(value.GetType().Name),
    };

    [GeneratedRegex("^[A-Za-z_$][A-Za-z0-9_$]*$")]
    private static partial Regex IdentifierPattern();

    private sealed class Bounds
    {
        public static readonly Bounds None = new();

        private int stringMin;
        private int? stringMax;
        private int itemsMin;
        private int? itemsMax;
        private (string Value, bool Exclusive)? numberMin;
        private (string Value, bool Exclusive)? numberMax;

        public bool Required { get; set; }

        public bool NotBlank { get; set; }

        public List<string> Patterns { get; } = [];

        public List<string> Refines { get; } = [];

        public string Suffix
        {
            get
            {
                var sb = new StringBuilder();
                if (stringMin > 0) sb.Append($".min({stringMin})");
                if (stringMax is { } sMax) sb.Append($".max({sMax})");
                if (itemsMin > 0) sb.Append($".min({itemsMin})");
                if (itemsMax is { } iMax) sb.Append($".max({iMax})");
                if (numberMin is { } nMin) sb.Append(nMin.Exclusive ? $".gt({nMin.Value})" : $".min({nMin.Value})");
                if (numberMax is { } nMax) sb.Append(nMax.Exclusive ? $".lt({nMax.Value})" : $".max({nMax.Value})");
                foreach (var pattern in Patterns) sb.Append($".regex({pattern})");
                foreach (var refine in Refines) sb.Append($".refine({refine})");
                return sb.ToString();
            }
        }

        public void String(int min, int? max)
        {
            stringMin = Math.Max(stringMin, min);
            stringMax = Tighter(stringMax, max);
        }

        public void Items(int min, int? max)
        {
            itemsMin = Math.Max(itemsMin, min);
            itemsMax = Tighter(itemsMax, max);
        }

        public void ClearStringChecks()
        {
            stringMin = 0;
            stringMax = null;
            Patterns.Clear();
            Refines.Clear();
            NotBlank = false;
        }

        public void Range(RangeAttribute range, string where)
        {
            if (range.OperandType != typeof(int) && range.OperandType != typeof(double))
            {
                throw new ContractsCodegenException($"{where}: a [Range] over {range.OperandType.Name} has no zod mapping");
            }

            numberMin = Number(range.Minimum, range.MinimumIsExclusive, double.NegativeInfinity);
            numberMax = Number(range.Maximum, range.MaximumIsExclusive, double.PositiveInfinity);
        }

        private static (string, bool)? Number(object value, bool exclusive, double unbounded)
        {
            var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return number.Equals(unbounded) ? null : (number.ToString("R", CultureInfo.InvariantCulture), exclusive);
        }

        private static int? Tighter(int? current, int? next) => (current, next) switch
        {
            (null, _) => next,
            (_, null) => current,
            _ => Math.Min(current.Value, next.Value),
        };
    }
}

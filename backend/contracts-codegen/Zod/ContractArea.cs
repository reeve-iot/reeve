using System.ComponentModel.DataAnnotations;

namespace Reeve.ContractsCodegen.Zod;

internal abstract class ContractArea
{
    public abstract string Name { get; }

    public abstract void Define(AreaBuilder area);
}

[Flags]
internal enum ContractDirections
{
    Response = 1,
    Request = 2,
}

internal sealed record HandWrittenSchema(string Module, string SchemaExport);

internal sealed record MemberKey(Type Type, string Member);

internal enum MemberTolerance
{
    Optional,
    LooseEnum,
    Default,
}

internal sealed record MemberOverride(MemberTolerance Tolerance, object? Value, string Reason);

internal sealed class EmptyCollection
{
    public static readonly EmptyCollection Instance = new();

    private EmptyCollection()
    {
    }
}

internal sealed class AreaBuilder
{
    private readonly string area;

    internal AreaBuilder(string area)
    {
        this.area = area;
    }

    internal string Name => area;

    internal List<(Type Type, ContractDirections Direction)> Roots { get; } = [];

    internal Dictionary<Type, string> Renames { get; } = [];

    internal Dictionary<MemberKey, List<MemberOverride>> Overrides { get; } = [];

    internal Dictionary<MemberKey, Type> ConstantBindings { get; } = [];

    internal Dictionary<Type, HandWrittenSchema> HandWrittenSchemas { get; } = [];

    internal Dictionary<Type, string> IgnoredValidation { get; } = [];

    public AreaBuilder Response<T>() => Root(typeof(T), ContractDirections.Response);

    public AreaBuilder Request<T>() => Root(typeof(T), ContractDirections.Request);

    public AreaBuilder Root(Type type, ContractDirections direction)
    {
        Roots.Add((type, direction));
        return this;
    }

    public AreaBuilder Rename<T>(string typeScriptName) => Rename(typeof(T), typeScriptName);

    public AreaBuilder Rename(Type type, string typeScriptName)
    {
        if (!Renames.TryAdd(type, typeScriptName))
        {
            throw new ContractsCodegenException($"area '{area}' renames {type.FullName} twice");
        }

        return this;
    }

    public AreaBuilder HandWritten<T>(string module, string schemaExport) => HandWrittenFor(typeof(T), module, schemaExport);

    public AreaBuilder HandWrittenFor(Type type, string module, string schemaExport)
    {
        if (!HandWrittenSchemas.TryAdd(type, new HandWrittenSchema(module, schemaExport)))
        {
            throw new ContractsCodegenException($"area '{area}' registers a hand-written schema for {type.FullName} twice");
        }

        return this;
    }

    public AreaBuilder IgnoreValidation<TAttribute>(string reason)
        where TAttribute : ValidationAttribute
    {
        RequireReason(reason, typeof(TAttribute).Name);
        IgnoredValidation[typeof(TAttribute)] = reason;
        return this;
    }

    public MemberRegistration Member<T>(string member) => new(this, new MemberKey(typeof(T), member));

    internal void AddOverride(MemberKey key, MemberOverride memberOverride)
    {
        RequireReason(memberOverride.Reason, $"{key.Type.Name}.{key.Member}");
        if (!Overrides.TryGetValue(key, out var list))
        {
            Overrides[key] = list = [];
        }

        if (list.Any(existing => existing.Tolerance == memberOverride.Tolerance))
        {
            throw new ContractsCodegenException($"area '{area}' sets {memberOverride.Tolerance} on {key.Type.Name}.{key.Member} twice");
        }

        list.Add(memberOverride);
    }

    internal void AddBinding(MemberKey key, Type constants)
    {
        if (!ConstantBindings.TryAdd(key, constants))
        {
            throw new ContractsCodegenException($"area '{area}' binds {key.Type.Name}.{key.Member} twice");
        }
    }

    private void RequireReason(string reason, string subject)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ContractsCodegenException($"area '{area}': the tolerance on {subject} needs a reason");
        }
    }
}

internal sealed class MemberRegistration(AreaBuilder area, MemberKey key)
{
    public MemberRegistration Optional(string reason)
    {
        area.AddOverride(key, new MemberOverride(MemberTolerance.Optional, null, reason));
        return this;
    }

    public MemberRegistration LooseEnum(string reason)
    {
        area.AddOverride(key, new MemberOverride(MemberTolerance.LooseEnum, null, reason));
        return this;
    }

    public MemberRegistration Default(object? value, string reason)
    {
        area.AddOverride(key, new MemberOverride(MemberTolerance.Default, value, reason));
        return this;
    }

    public MemberRegistration DefaultEmpty(string reason)
    {
        area.AddOverride(key, new MemberOverride(MemberTolerance.Default, EmptyCollection.Instance, reason));
        return this;
    }

    public MemberRegistration Constants(Type constants)
    {
        area.AddBinding(key, constants);
        return this;
    }

    public MemberRegistration Member<T>(string member) => area.Member<T>(member);
}

internal sealed class ContractsCodegenException(string message) : Exception(message);

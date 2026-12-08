using System.Reflection;
using System.Text.Json;

namespace Reeve.Application.Tests.Plugins;

internal sealed class DistinctValueFactory
{
    private const int MaxDepth = 4;

    private readonly HashSet<Type> _absent;
    private readonly bool _inverted;
    private int _next;
    private bool _flag;

    public DistinctValueFactory(params Type[] absent)
        : this(false, absent)
    {
    }

    public DistinctValueFactory(bool inverted, params Type[] absent)
    {
        _inverted = inverted;
        _absent = [.. absent];
    }

    public T Create<T>() => (T)Create(typeof(T))!;

    public object? Create(Type type) => Create(type, 0);

    private object? Create(Type type, int depth)
    {
        if (_absent.Contains(type))
            return null;

        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return Create(underlying, depth);

        if (type == typeof(string)) return $"s{++_next}";
        if (type == typeof(object)) return $"o{++_next}";
        if (type == typeof(Guid)) return new Guid(++_next, 0, 0, new byte[8]);
        if (type == typeof(bool)) return NextBool();
        if (type == typeof(int)) return ++_next;
        if (type == typeof(long)) return (long)++_next;
        if (type == typeof(double)) return ++_next + 0.5;
        if (type == typeof(DateTimeOffset)) return new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(++_next);
        if (type == typeof(JsonElement)) return JsonDocument.Parse($"{{\"v\":{++_next}}}").RootElement.Clone();
        if (type.IsEnum)
        {
            var values = Enum.GetValues(type).Cast<object>().ToArray();
            return values[(++_next + (_inverted ? 1 : 0)) % values.Length];
        }

        if (type.IsGenericType)
        {
            var arguments = type.GetGenericArguments();
            var definition = type.GetGenericTypeDefinition();
            if (arguments.Length == 2 && arguments[0] == typeof(string) && IsDictionary(definition))
            {
                var dictionary = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments))!;
                dictionary[$"k{++_next}"] = Create(arguments[1], depth + 1);
                return dictionary;
            }

            if (arguments.Length == 1 && type.IsAssignableFrom(arguments[0].MakeArrayType()))
            {
                var items = Array.CreateInstance(arguments[0], depth >= MaxDepth ? 0 : 1);
                if (items.Length == 1)
                    items.SetValue(Create(arguments[0], depth + 1), 0);
                return items;
            }
        }

        return CreateObject(type, depth);
    }

    private bool NextBool()
    {
        _flag = !_flag;
        return _flag != _inverted;
    }

    private static bool IsDictionary(Type definition) =>
        definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(IDictionary<,>) || definition == typeof(Dictionary<,>);

    private object CreateObject(Type type, int depth)
    {
        var constructor = type.GetConstructors().OrderByDescending(candidate => candidate.GetParameters().Length).FirstOrDefault();
        var parameters = constructor?.GetParameters() ?? [];
        var instance = constructor is null
            ? Activator.CreateInstance(type)!
            : constructor.Invoke([.. parameters.Select(parameter => Create(parameter.ParameterType, depth + 1))]);

        var named = parameters.Select(parameter => parameter.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.SetMethod is not { IsPublic: true } || named.Contains(property.Name))
                continue;
            property.SetValue(instance, Create(property.PropertyType, depth + 1));
        }

        return instance;
    }
}

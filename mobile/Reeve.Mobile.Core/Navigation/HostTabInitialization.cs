using System.Collections.Concurrent;
using System.Reflection;
using System.Windows.Input;

namespace Reeve.Mobile.Core.Navigation;

public static class HostTabInitializer
{
    private static readonly ConcurrentDictionary<Type, (PropertyInfo? Command, MethodInfo? Initialize)> ReflectionCache = new();

    public static bool TryInvokeInitialize(object? viewModel, out Task task)
    {
        task = Task.CompletedTask;
        if (viewModel is null)
        {
            return false;
        }

        var type = viewModel.GetType();
        var (commandProperty, method) = ReflectionCache.GetOrAdd(
            type,
            static t => (t.GetProperty("InitializeCommand"), FindInitializeAsync(t)));

        if (commandProperty?.GetValue(viewModel) is ICommand command)
        {
            if (!command.CanExecute(null))
            {
                return false;
            }

            command.Execute(null);
            return true;
        }

        if (method is not null)
        {
            var args = method.GetParameters().Length == 0
                ? null
                : new object?[] { CancellationToken.None };
            task = method.Invoke(viewModel, args) as Task ?? Task.CompletedTask;
            return true;
        }

        return false;
    }

    private static MethodInfo? FindInitializeAsync(Type type)
    {
        foreach (var candidate in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (candidate.Name != "InitializeAsync" || !typeof(Task).IsAssignableFrom(candidate.ReturnType))
            {
                continue;
            }

            var parameters = candidate.GetParameters();
            if (parameters.Length == 0)
            {
                return candidate;
            }

            if (parameters.Length == 1 && parameters[0].ParameterType == typeof(CancellationToken))
            {
                return candidate;
            }
        }

        return null;
    }
}

public sealed class HostTabInitializationState<TTab>
    where TTab : notnull
{
    private readonly HashSet<TTab> initialized = new();

    public bool NeedsInitialization(TTab tab) => !initialized.Contains(tab);

    public bool IsInitialized(TTab tab) => initialized.Contains(tab);

    public void MarkInitialized(TTab tab) => initialized.Add(tab);

    public void Reset() => initialized.Clear();
}

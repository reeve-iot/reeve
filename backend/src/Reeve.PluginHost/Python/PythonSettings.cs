using System.Diagnostics.CodeAnalysis;
using Reeve.PluginHost.Protocol.Python;

namespace Reeve.PluginHost.Python;

internal sealed record PythonSettings(PythonChoice? Choice, PythonSource Source, string Folder)
{
    public const string FolderName = "reeve-pool-python";

    public static bool TryRead(Func<string, string?> lookup, string poolId, string filesBase, [NotNullWhen(true)] out PythonSettings? settings, [NotNullWhen(false)] out string? error)
    {
        settings = null;
        error = null;
        var name = lookup(PythonRuntime.ChoiceVariable) ?? PythonChoice.None;
        var choice = PythonChoice.Find(name);
        if (choice is null && name != PythonChoice.None)
        {
            error = $"{PythonRuntime.ChoiceVariable} must be {PythonChoice.None} or a Python this pool can install: {string.Join(", ", PythonChoice.All.Select(static choice => choice.Name))}.";
            return false;
        }

        Uri? mirror = null;
        if (lookup(PythonRuntime.SourceVariable) is { Length: > 0 } address
            && !(Uri.TryCreate(address, UriKind.Absolute, out mirror) && mirror is { Scheme: "http" or "https", UserInfo: "" }))
        {
            error = $"{PythonRuntime.SourceVariable} must be the http or https address of a directory that holds SHA256SUMS and the archives it names, without a user name and password.";
            return false;
        }

        settings = new PythonSettings(choice, new PythonSource(mirror), Path.Combine(filesBase, FolderName, poolId));
        return true;
    }
}

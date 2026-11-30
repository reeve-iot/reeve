using System.Text;
using Microsoft.Extensions.Options;
using Reeve.Cluster.Redis;

namespace Reeve.Api.ClusterHost;

public sealed class ClusterAskAuthenticationOptions
{
    public const string SectionName = "Cluster:Redis";

    public const int MinimumKeyBytes = 32;

    public string? AskAuthenticationKey { get; set; }

    public string? AskAuthenticationPreviousKey { get; set; }

    public bool AcceptUnauthenticatedAsks { get; set; }

    public bool AllowNoAskAuthenticationKey { get; set; }

    internal static string Setting(string name) => $"{SectionName}:{name}";

    internal static byte[]? KeyBytes(string? key) =>
        string.IsNullOrEmpty(key) ? null : Encoding.UTF8.GetBytes(key);

    internal static bool IsLongEnough(string? key) =>
        KeyBytes(key) is { Length: >= MinimumKeyBytes };

    internal void ApplyTo(ClusterRedisOptions options)
    {
        if (!IsLongEnough(AskAuthenticationKey))
        {
            return;
        }

        options.AskAuthenticationKey = KeyBytes(AskAuthenticationKey);
        if (IsLongEnough(AskAuthenticationPreviousKey))
        {
            options.AskAuthenticationPreviousKeys.Add(KeyBytes(AskAuthenticationPreviousKey)!);
        }

        options.AcceptUnauthenticatedAsks = AcceptUnauthenticatedAsks;
    }
}

public sealed class ClusterAskAuthenticationOptionsValidator : IValidateOptions<ClusterAskAuthenticationOptions>
{
    private static readonly string Key = ClusterAskAuthenticationOptions.Setting(nameof(ClusterAskAuthenticationOptions.AskAuthenticationKey));
    private static readonly string PreviousKey = ClusterAskAuthenticationOptions.Setting(nameof(ClusterAskAuthenticationOptions.AskAuthenticationPreviousKey));
    private static readonly string Accept = ClusterAskAuthenticationOptions.Setting(nameof(ClusterAskAuthenticationOptions.AcceptUnauthenticatedAsks));
    private static readonly string AllowNoKey = ClusterAskAuthenticationOptions.Setting(nameof(ClusterAskAuthenticationOptions.AllowNoAskAuthenticationKey));

    public ValidateOptionsResult Validate(string? name, ClusterAskAuthenticationOptions options)
    {
        var failures = new List<string>();
        var hasKey = !string.IsNullOrEmpty(options.AskAuthenticationKey);

        if (!hasKey && !options.AllowNoAskAuthenticationKey)
        {
            failures.Add(
                $"{Key} is required: without it anyone who can write to Redis can make this replica run any cluster Ask "
                + $"handler and forge the answers it returns. Give every replica the same secret of at least "
                + $"{ClusterAskAuthenticationOptions.MinimumKeyBytes} bytes ({Key}_FILE reads it from a file; "
                + $"`openssl rand -hex 32` makes one), or set {AllowNoKey}=true to run the relay unauthenticated.");
        }

        if (hasKey && !ClusterAskAuthenticationOptions.IsLongEnough(options.AskAuthenticationKey))
        {
            failures.Add($"{Key} must be at least {ClusterAskAuthenticationOptions.MinimumKeyBytes} bytes (UTF-8).");
        }

        if (!string.IsNullOrEmpty(options.AskAuthenticationPreviousKey))
        {
            if (!hasKey)
            {
                failures.Add($"{PreviousKey} only verifies during a rotation and needs {Key} to be set as well.");
            }
            else if (!ClusterAskAuthenticationOptions.IsLongEnough(options.AskAuthenticationPreviousKey))
            {
                failures.Add($"{PreviousKey} must be at least {ClusterAskAuthenticationOptions.MinimumKeyBytes} bytes (UTF-8).");
            }
        }

        if (options.AcceptUnauthenticatedAsks && !hasKey)
        {
            failures.Add($"{Accept} only applies while introducing {Key}; set the key as well, or remove the flag.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

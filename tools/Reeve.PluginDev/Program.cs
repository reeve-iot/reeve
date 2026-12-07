using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginDev.Observe;

namespace Reeve.PluginDev;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(new StandardErrorLoggerProvider()));
        var log = loggerFactory.CreateLogger("reeve-plugindev");

        if (args.Length == 0)
        {
            Console.WriteLine(UsageText);
            return 2;
        }

        try
        {
            var rest = args[1..];
            return args[0] switch
            {
                "watch" => Help(rest, UsageText) ?? await WatchCommand.RunAsync(rest, log, loggerFactory),
                "test" => Help(rest, UsageText) ?? await TestCommand.RunAsync(rest, log),
                "validate" => Help(rest, UsageText) ?? await ValidateCommand.RunAsync(rest, log, loggerFactory),
                "deploy" => Help(rest, UsageText, hasVerb: true) ?? await DeployCommand.RunAsync(rest, log),
                "pack" => Help(rest, PackCommand.Usage) ?? await PackCommand.RunAsync(rest, log),
                "declare" => Help(rest, DeclareCommand.Usage) ?? await DeclareCommand.RunAsync(rest, log),
                "observe" => Help(rest, ObserveCommand.Usage, hasVerb: true) ?? await ObserveCommand.RunAsync(rest, log),
                "--help" or "-h" or "help" => PrintToolUsage(),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (MissingArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(UsageText);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"reeve-plugindev failed: {ex}");
            return 1;
        }
    }

    private static int PrintToolUsage()
    {
        Console.WriteLine(UsageText);
        return 0;
    }

    private static int? Help(string[] args, string usage, bool hasVerb = false)
    {
        var tail = hasVerb && args is [var verb, ..] && !verb.StartsWith('-') ? args[1..] : args;
        if (!CommandLineArgs.IsHelp(args) && !CommandLineArgs.IsHelp(tail)) return null;
        Console.WriteLine(usage);
        return 0;
    }

    private const string UsageText = @"reeve-plugindev — plugin author workflow helper.

Usage:
  reeve-plugindev watch    --project <path> --backend <url> --instance <id> [--debounce-ms 250]
                               Rebuild on change; POST to <backend>/api/plugins/instances/{instance}/reload.
  reeve-plugindev test     --project <path>
                               Run `dotnet test` against the project's tests/ subfolder using the TestKit harness.
  reeve-plugindev validate --manifest <path> --dll <path> [--sdk-version <semver>] [--metadata-only]
                               Run the host's pre-flight validator (MetadataLoadContext only — no code execution),
                               then load the plugin's code in this process, describe it and compare it with the
                               manifest's `declared` section. --metadata-only skips the second step and runs no
                               plugin code. Prints the structured result without uploading anything.
  reeve-plugindev deploy validate <manifest> [--schema <path>]
                               Validate the manifest's `deployment` section OFFLINE against the published
                               deployment.schema.json (embedded; --schema overrides), the strict parser of the reeve-workloads
                               library and the Reeve extension validator.
                               Clear PASS/FAIL with pointer-path errors. Exit 0 = valid, 1 = invalid.
  reeve-plugindev deploy render <manifest> --provider kubernetes|compose|manual [--out <dir>]
                               [--gateway-url <url>] [--reveal-token] [--params <json>] [--plugin-type-id <id>]
                               Render the deploy artifacts (k8s objects / compose service / helm-values) from the
                               SAME desired-spec + renderer registry the backend manual provider uses. A revealed
                               token is a PLACEHOLDER (rwt_PLACEHOLDER) — never a real credential at author time.
                               Optional host roots come from Tls__TrustedCaCertificates (single-line PEM;
                               encode line breaks as literal \n).
  reeve-plugindev pack --project <path> [--manifest <path>] [--out <dir>] (--key <pem> [--signed-by <label>] | --unsigned) [--version <version>]
                               Publish every evaluated target framework into an OCI layer.
  reeve-plugindev declare --manifest <path>
                               Describe the plugin build beside the manifest (or every build under builds) the way the
                               plugin host would and write the result into the manifest's declared section.
  reeve-plugindev observe replay --plugin <dll> --frames <frames.jsonl>
                               [--instance <guid>] [--timeout-seconds 30]
                               Replay a frame file into TWO copies of the plugin in memory. The owner receives every
                               frame the way the host delivers it: a private kind through the data-frame ingestor,
                               state, discovered and snapshot frames through the telemetry ingestor, health nowhere.
                               The frames of the kinds the plugin replicates are then handed to a second copy's
                               observer. Exit 3 if the observer calls an effect-causing host facade, if its state ends
                               up different from the owner's, if it fails to apply what the owner ingested, or if the
                               owner's checkpoint is empty, unchanged by the replay, or the follower's is empty.
                               Exit 2 if the run could not certify anything: no frame of a replicated kind, no
                               checkpoint source, or no checkpoint from either copy. It compares a replica with the
                               owner; it cannot tell whether the owner itself is whole, and it does not cover the
                               transport between replicas, which is the host's.
";

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown subcommand '{command}'. Run with --help for usage.");
        return 2;
    }
}

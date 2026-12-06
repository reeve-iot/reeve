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

        if (UsageForHelpRequest(args) is { } usage)
        {
            Console.WriteLine(usage);
            return 0;
        }

        try
        {
            return args[0] switch
            {
                "watch" => await WatchCommand.RunAsync(args[1..], log, loggerFactory),
                "test" => await TestCommand.RunAsync(args[1..], log),
                "validate" => await ValidateCommand.RunAsync(args[1..], log, loggerFactory),
                "deploy" => await DeployCommand.RunAsync(args[1..], log),
                "pack" => await PackCommand.RunAsync(args[1..], log),
                "declare" => await DeclareCommand.RunAsync(args[1..], log),
                "observe" => await ObserveCommand.RunAsync(args[1..], log),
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

    private static string? UsageForHelpRequest(string[] args)
    {
        var tail = args[1..];
        if (args[0] == "deploy" && tail is ["validate" or "render", ..]) tail = tail[1..];
        else if (args[0] == "observe" && tail is ["replay", ..]) tail = tail[1..];
        if (!CommandLineArgs.IsHelp(tail)) return null;
        return args[0] switch
        {
            "declare" => DeclareCommand.Usage,
            "pack" => PackCommand.Usage,
            "observe" => ObserveCommand.Usage,
            "watch" or "test" or "validate" or "deploy" => UsageText,
            _ => null,
        };
    }

    private const string UsageText = @"reeve-plugindev — plugin author workflow helper.

Usage:
  reeve-plugindev watch    --project <path> --backend <url> --instance <id> [--debounce-ms 250]
                               Rebuild on change; POST to <backend>/api/plugins/instances/{instance}/reload.
  reeve-plugindev test     --project <path>
                               Run `dotnet test` against the project's tests/ subfolder using the TestKit harness.
  reeve-plugindev validate --manifest <path> --dll <path> [--host-version <semver>] [--metadata-only]
                               Run the host's pre-flight validator (MetadataLoadContext only — no code execution),
                               then load the plugin's code in this process, describe it and compare it with the
                               manifest's `declared` section. --metadata-only skips the second step and runs no
                               plugin code. Prints the structured result without uploading anything.
  reeve-plugindev deploy validate <manifest> [--schema <path>]
                               Validate the manifest's `deployment` section OFFLINE against the published
                               deployment.schema.json (embedded; --schema overrides) + the strict backend parser.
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
  reeve-plugindev observe replay --plugin <dll> --frames <frames.jsonl> --redis <host:port>
                               [--instance <guid>] [--timeout-seconds 30] [--batch-interval-ms 5] [--poll-ms 20]
                               [--allow-shared-redis]
                               Replay a frame file into TWO copies of the plugin over a real Redis: the owner's
                               ingestor writes the stream, a second copy's observer reads it back. Exit 3 if the
                               observer calls an effect-causing host facade, if its state ends up different from
                               the owner's, or if it never received what the owner assigned. Exit 2 if the run
                               could not certify anything — no frame of a replicated kind, an owner checkpoint
                               that never moved, or a Redis that is not the replay's to write into and wipe
                               (--allow-shared-redis overrides that last one). It compares a replica with the
                               owner; it cannot tell whether the owner itself is whole.
";

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown subcommand '{command}'. Run with --help for usage.");
        return 2;
    }
}

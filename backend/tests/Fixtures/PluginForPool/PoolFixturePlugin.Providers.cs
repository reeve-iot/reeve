using System.Text;
using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Onboarding;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin
{
    private const int HugeResponseLength = 2 * 1024 * 1024;

    private async Task<IReadOnlyList<DiscoveredCandidate>> DiscoverFixtureAsync(CancellationToken cancellationToken)
    {
        switch (Setting("discovery", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("discovery refused");
            case "wait":
                Probe("discover-waiting");
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Probe("discover-cancelled");
                    throw;
                }

                return [];
            case "candidates":
                return
                [
                    new DiscoveredCandidate(
                        "mdns",
                        "dev-1",
                        "pool-fixture",
                        new Dictionary<string, object?>
                        {
                            ["host"] = "192.0.2.7",
                            ["port"] = 8080,
                            ["ratio"] = 0.5,
                            ["secure"] = true,
                            ["none"] = null,
                            ["nested"] = new Dictionary<string, object?> { ["a"] = 1 },
                            ["raw"] = JsonDocument.Parse("[1,2]").RootElement.Clone(),
                        }),
                    new DiscoveredCandidate("ssdp", "dev-2", null, new Dictionary<string, object?>()),
                ];
            case "huge":
                return [new DiscoveredCandidate(new string('t', 10_000), new string('i', 10_000), new string('s', 10_000), new Dictionary<string, object?>())];
            case "unwritable":
                return [new DiscoveredCandidate("mdns", "dev-1", null, new Dictionary<string, object?> { ["fine"] = 1, ["broken"] = new Action(() => { }) })];
            case "getter-throws":
                return [new DiscoveredCandidate("mdns", "dev-1", null, new Dictionary<string, object?> { ["broken"] = new ThrowingDiscoveryValue() })];
            default:
                return [];
        }
    }

    private OnboardingContext FixtureOnboardingContext()
    {
        if (Setting("onboarding", "") == "throw")
        {
            throw new InvalidOperationException("onboarding context refused");
        }

        return Setting("onboarding", "") == "thread"
            ? new OnboardingContext { Thread = new ThreadOperationalDataset("0e080000000000010000", "border-agent-1") }
            : new OnboardingContext();
    }

    private async Task<CommissionResult> CompleteFixtureAsync(OnboardingResult result, OnboardingContext context, CancellationToken cancellationToken)
    {
        switch (Setting("commission", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("commission refused");
            case "wait":
                Probe("commission-waiting");
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Probe("commission-cancelled");
                    throw;
                }

                break;
            case "echo":
                return new CommissionResult(
                    $"{result.NetworkLocation}/{result.DeviceDescriptor.VendorId}-{result.DeviceDescriptor.ProductId}-{result.DeviceDescriptor.DeviceType}",
                    $"{result.Passcode}|{context.Thread?.OperationalDatasetTlv ?? "none"}|{context.Thread?.BorderAgentId ?? "none"}",
                    Enum.Parse<CommissionStatus>(Setting("commission-status", nameof(CommissionStatus.Commissioned))));
        }

        return new CommissionResult("node", "fabric", Enum.Parse<CommissionStatus>(Setting("commission-status", nameof(CommissionStatus.Commissioned))));
    }

    private async Task<HttpEndpointResponse> HandleFixtureAsync(HttpEndpointRequest request, CancellationToken cancellationToken)
    {
        switch (Setting("http", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("http refused");
            case "wait":
                Probe("http-waiting");
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Probe("http-cancelled");
                    throw;
                }

                break;
            case "huge":
                return new HttpEndpointResponse(200, new Dictionary<string, string>(), new string('x', HugeResponseLength));
            case "length":
                return new HttpEndpointResponse(200, new Dictionary<string, string>(), request.Body?.Length.ToString() ?? "none");
            case "echo":
                var headers = string.Join(",", request.Headers.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
                return new HttpEndpointResponse(
                    201,
                    new Dictionary<string, string> { ["content-type"] = "text/plain", ["x-method"] = request.Method },
                    new StringBuilder().Append(request.Method).Append('|').Append(request.Path).Append('|').Append(request.Query ?? "none").Append('|').Append(headers).Append('|').Append(request.Body ?? "none").ToString());
        }

        return new HttpEndpointResponse(200, new Dictionary<string, string>(), request.Path);
    }

    private sealed class ThrowingDiscoveryValue
    {
        public string Name => throw new ApplicationException("discovery getter refused");
    }
}

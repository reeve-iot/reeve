using System.Globalization;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace PluginForPool;

public sealed class FixtureFlowLog
{
    private readonly List<string> _entries = [];
    private readonly Lock _lock = new();

    public void Add(string entry)
    {
        lock (_lock)
        {
            _entries.Add(entry);
        }
    }

    public string Text()
    {
        lock (_lock)
        {
            return string.Join(",", _entries);
        }
    }
}

internal static class FixtureFlowSteps
{
    private const string ShownStepId = "shown";
    private const string ShownTitle = "Shown";
    public static async Task<ConfigFlowResult?> RunAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> prior,
        IPluginHostServices host,
        FixtureFlowLog log,
        string context,
        OAuthCallbackResult? oauth,
        CancellationToken cancellationToken)
    {
        switch (stepId)
        {
            case "next":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.Form("second", "Second", [new PluginConfigField("name", "Name", PluginConfigFieldType.Text, false, false, null, null)]));
            case "finish":
                return new ConfigFlowResult.Finish(new Dictionary<string, object?> { ["host"] = "example", ["port"] = 8080, ["enabled"] = true, ["nothing"] = null });
            case "retry":
                return new ConfigFlowResult.Retry("again");
            case "error":
                return new ConfigFlowResult.Error("broken");
            case "poll":
                return new ConfigFlowResult.Poll("wait", 500);
            case "bad-final":
                return new ConfigFlowResult.Finish(new Dictionary<string, object?> { ["fine"] = 1, ["bad"] = new Func<int>(() => 1) });
            case "throw":
                throw new InvalidOperationException("step refused");
            case "types":
                return new ConfigFlowResult.Retry(string.Join(";", answers.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}:{pair.Value?.GetType().Name ?? "null"}")));
            case "values":
                return new ConfigFlowResult.Retry(string.Join(";", answers.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}")));
            case "prior":
                return new ConfigFlowResult.Retry(string.Join(";", prior.OrderBy(step => step.Key, StringComparer.Ordinal).SelectMany(step => step.Value.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{step.Key}.{pair.Key}={pair.Value}:{pair.Value?.GetType().Name ?? "null"}"))));
            case "case-lookup":
                return new ConfigFlowResult.Retry($"{answers["HOST"]}|{prior["one"]["NAME"]}");
            case "context":
                return new ConfigFlowResult.Retry(context);
            case "oauth":
                return new ConfigFlowResult.Retry(oauth is null ? "no-oauth" : string.Join("|", oauth.AccessToken, oauth.RefreshToken ?? "no-refresh", oauth.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture), oauth.Scope));
            case "ended-log":
                return new ConfigFlowResult.Retry(log.Text());
            case "facade":
                return new ConfigFlowResult.Retry(await FacadeAsync(answers, host, cancellationToken));
            case "show-form":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.Form(
                    ShownStepId,
                    ShownTitle,
                    [
                        new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, "localhost", "The host"),
                        new PluginConfigField("mode", "Mode", PluginConfigFieldType.Select, false, false, "a", null) { Options = [new("a", "Alpha"), new("b", "Beta")] },
                        new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, true, true, null, null),
                    ],
                    "Described",
                    true));
            case "show-info":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage(ShownStepId, ShownTitle, "Described", true));
            case "show-polling":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.Polling(ShownStepId, ShownTitle, 1500));
            case "show-validate":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.Validate(ShownStepId, ShownTitle));
            case "show-client-value":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.ClientValue(ShownStepId, ShownTitle, "qr", new Dictionary<string, string> { ["hint"] = "front" }));
            case "show-oauth2":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.OAuth2(
                    ShownStepId,
                    ShownTitle,
                    new OAuth2StepDefinition(
                        new Uri("https://login.example/authorize"),
                        new Uri("https://login.example/token"),
                        "client-1",
                        "client-secret-1",
                        ["read", "write"],
                        false,
                        new Dictionary<string, string> { ["prompt"] = "consent" })));
            case "show-relative":
                return new ConfigFlowResult.NextStep(ConfigFlowStep.OAuth2(
                    ShownStepId,
                    ShownTitle,
                    new OAuth2StepDefinition(new Uri("https://login.example/authorize"), new Uri("/token", UriKind.Relative), "client-1", "client-secret-1", [])));
            default:
                return await FixtureFlowExtras.RunAsync(stepId, answers, host, log, cancellationToken);
        }
    }

    private static async Task<string> FacadeAsync(IReadOnlyDictionary<string, object?> answers, IPluginHostServices host, CancellationToken cancellationToken)
    {
        var config = answers.Where(pair => pair.Value is string).ToDictionary(pair => pair.Key, pair => (string)pair.Value!);
        var lines = new List<string>();
        await FixtureFacadeActions.RunAsync(config, host, lines.Add, cancellationToken);
        return string.Join("|", lines);
    }
}

public sealed class FixtureRepairFlow(FixtureFlowLog log) : IRepairFlow
{
    public string RepairFlowId => "fixture-repair";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form("repair-start", "Repair", [new PluginConfigField("code", "Code", PluginConfigFieldType.Text, true, false, null, null)], "Repair it");

    public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken) =>
        await FixtureFlowSteps.RunAsync(stepId, answers, context.PriorStepAnswers, context.HostServices, log, $"{context.FlowId}|{context.UserId}|{context.PluginInstanceId}|{context.IssueId}|{context.RepairFlowId}", null, cancellationToken)
        ?? new ConfigFlowResult.Error($"The fixture repair has no step {stepId}.");
}

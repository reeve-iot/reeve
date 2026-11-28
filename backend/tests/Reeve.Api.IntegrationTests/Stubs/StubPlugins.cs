using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Diagnostics;

namespace Reeve.Api.IntegrationTests.Stubs
{
internal static class StubPluginHealth
{
    public static PluginHealthReport Healthy() =>
        new(PluginHealthStatus.Healthy, "stub", DateTimeOffset.UnixEpoch);
}

internal sealed class StubInputPlugin(IReadOnlyDictionary<string, object?> diagnostics)
    : IInputPlugin, IPluginDiagnostics
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => StubPluginHealth.Healthy();
    public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct) => Task.FromResult(diagnostics);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class StubOutputPlugin : IOutputPlugin
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => StubPluginHealth.Healthy();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class StubNotificationSinkPlugin : INotificationSink
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => StubPluginHealth.Healthy();
    public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<NotificationChannelResult>>(Array.Empty<NotificationChannelResult>());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

}

namespace Reeve.Plugins.Zigbee2Mqtt
{
    public sealed class Zigbee2MqttPluginFactory : IPluginFactory
    {
        public string PluginTypeId => "zigbee2mqtt";
        public string DisplayName => "Zigbee2MQTT";
        public string Description => "Integrates with a Zigbee2MQTT instance over MQTT to discover and control Zigbee devices.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.MqttOutbound };
        public IReadOnlyList<string> RequestedHosts => new[] { "config:Host:host" };
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        [
            new("Host", "MQTT Host", PluginConfigFieldType.Text, true, false, "localhost", null),
            new("Port", "MQTT Port", PluginConfigFieldType.Integer, true, false, "1883", null),
            new("TopicPrefix", "Topic Prefix", PluginConfigFieldType.Text, true, false, "zigbee2mqtt", null),
            new("ClientId", "Client ID", PluginConfigFieldType.Text, true, false, "reeve-zigbee2mqtt", null),
            new("Username", "Username", PluginConfigFieldType.Text, false, false, null, null),
            new("Password", "Password", PluginConfigFieldType.Password, false, true, null, null),
        ];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new Reeve.Api.IntegrationTests.Stubs.StubInputPlugin(new Dictionary<string, object?>
            {
                ["bridgeOnline"] = false,
                ["lastMessageAt"] = null,
                ["deviceCount"] = null,
                ["permitJoinActive"] = null,
            });
    }
}

namespace Reeve.Plugins.HaMqttDiscovery
{
    public sealed class HaMqttDiscoveryPluginFactory : IPluginFactory
    {
        public string PluginTypeId => "ha-mqtt-discovery";
        public string DisplayName => "Home Assistant MQTT Discovery";
        public string Description => "Automatically discovers devices via the Home Assistant MQTT Auto Discovery protocol.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.MqttOutbound };
        public IReadOnlyList<string> RequestedHosts => new[] { "config:Host:host" };
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        [
            new("Host", "MQTT Host", PluginConfigFieldType.Text, true, false, "localhost", null),
            new("Port", "MQTT Port", PluginConfigFieldType.Integer, true, false, "1883", null),
            new("DiscoveryPrefix", "Discovery Prefix", PluginConfigFieldType.Text, true, false, "homeassistant", null),
            new("ClientId", "Client ID", PluginConfigFieldType.Text, true, false, "reeve-ha-discovery", null),
            new("Username", "Username", PluginConfigFieldType.Text, false, false, null, null),
            new("Password", "Password", PluginConfigFieldType.Password, false, true, null, null),
        ];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new Reeve.Api.IntegrationTests.Stubs.StubInputPlugin(new Dictionary<string, object?>
            {
                ["topicsSubscribed"] = 0,
                ["configsParsed"] = 0,
            });
    }
}

namespace Reeve.Plugins.ESPHome
{
    public sealed class ESPHomePluginFactory : IPluginFactory
    {
        public string PluginTypeId => "esphome";
        public string DisplayName => "ESPHome";
        public string Description => "Integrates with ESPHome devices using their native Protobuf API.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.Storage };
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        [
            new("MdnsEnabled", "mDNS Enabled", PluginConfigFieldType.Boolean, true, false, "true", null),
            new("MdnsScanIntervalMinutes", "mDNS Scan Interval (min)", PluginConfigFieldType.Integer, true, false, "5", null),
            new("StaticHosts", "Static hosts", PluginConfigFieldType.LargeText, false, false, "", null),
            new("ExportUnknownDevices", "Export unknown devices", PluginConfigFieldType.Boolean, false, false, "false", null),
        ];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new Reeve.Api.IntegrationTests.Stubs.StubInputPlugin(new Dictionary<string, object?>
            {
                ["discoveredNodeCount"] = 0,
                ["connectedNodeIds"] = new List<object?>(),
                ["lastDiscoveryAt"] = null,
            });
    }
}

namespace Reeve.Plugins.Notifications
{
    public sealed class NotificationsPluginFactory : IPluginFactory
    {
        public string PluginTypeId => "notifications";
        public string DisplayName => "Notifications (Webhook, Email, FCM)";
        public string Description => "Sends notifications via webhook, email (SMTP), FCM (Android) and APNs (iOS).";
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.HttpOutbound, PluginPermissions.UsersPush };
        public IReadOnlyList<string> RequestedHosts { get; } = ["*"];
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        [
            new("WebhookUrl", "Webhook URL", PluginConfigFieldType.Text, false, false, null, null),
            new("WebhookMethod", "Webhook Method", PluginConfigFieldType.Text, false, false, "POST", null),
            new("SmtpHost", "SMTP Host", PluginConfigFieldType.Text, false, false, null, null),
            new("SmtpPort", "SMTP Port", PluginConfigFieldType.Integer, false, false, "587", null),
            new("SmtpUseSsl", "Use SSL/TLS", PluginConfigFieldType.Boolean, false, false, "true", null),
            new("SmtpUsername", "SMTP Username", PluginConfigFieldType.Text, false, false, null, null),
            new("SmtpPassword", "SMTP Password", PluginConfigFieldType.Password, false, true, null, null),
            new("SmtpFrom", "From Email", PluginConfigFieldType.Text, false, false, "reeve@example.com", null),
            new("SmtpTo", "To Email", PluginConfigFieldType.Text, false, false, null, null),
            new("FcmServiceAccountJson", "FCM Service Account JSON", PluginConfigFieldType.LargeText, false, true, null, null),
            new("ApnsP8Key", "APNs P8 Private Key", PluginConfigFieldType.LargeText, false, true, null, null),
            new("ApnsKeyId", "APNs Key ID", PluginConfigFieldType.Text, false, false, null, null),
            new("ApnsTeamId", "APNs Team ID", PluginConfigFieldType.Text, false, false, null, null),
            new("ApnsBundleId", "APNs Bundle ID", PluginConfigFieldType.Text, false, false, null, null),
        ];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new Reeve.Api.IntegrationTests.Stubs.StubNotificationSinkPlugin();
    }
}

namespace Reeve.Plugins.DiscordWebhook
{
    public sealed class DiscordWebhookPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public const string TypeId = "discord-webhook";

        private static readonly Regex WebhookUrlRegex = new(
            @"^https://(discord\.com|ptb\.discord\.com|canary\.discord\.com)/api/webhooks/\d+/[A-Za-z0-9_\-]+$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly IHttpClientFactory? httpClientFactory;

        public DiscordWebhookPluginFactory(IHttpClientFactory? httpClientFactory = null) =>
            this.httpClientFactory = httpClientFactory;

        public string PluginTypeId => TypeId;
        public string DisplayName => "Discord Webhook";
        public string Description => "Sends messages and system-alert embeds to a Discord channel via a webhook URL.";
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyList<string> RequestedPermissions => new[] { PluginPermissions.HttpOutbound, PluginPermissions.Settings };
        public IReadOnlyList<string> RequestedHosts { get; } = ["discord.com", "ptb.discord.com", "canary.discord.com"];
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        [
            new("WebhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, true, null, null),
            new("DisplayName", "Display Name", PluginConfigFieldType.Text, false, false, "Reeve", null),
            new("AvatarUrl", "Avatar URL", PluginConfigFieldType.Text, false, false, null, null),
        ];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new Reeve.Api.IntegrationTests.Stubs.StubOutputPlugin();

        public ConfigFlowStep? StartStep => ConfigFlowStep.InfoMessage(
            id: "step-info",
            title: "Connect a Discord Channel",
            description: "To connect a Discord channel, you need a Webhook URL. Once you have the URL, click Continue to paste it in.");

        public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct) =>
            stepId switch
            {
                "step-info" => HandleInfoStep(),
                "step-form" => HandleFormStep(answers),
                "step-validate" => await HandleValidateStepAsync(context, ct),
                _ => new ConfigFlowResult.Error($"Unknown Discord webhook config-flow step '{stepId}'."),
            };

        private static ConfigFlowResult HandleInfoStep() =>
            new ConfigFlowResult.NextStep(ConfigFlowStep.Form(
                id: "step-form",
                title: "Webhook Configuration",
                fields:
                [
                    new("WebhookUrl", "Discord Webhook URL", PluginConfigFieldType.Text, true, true, null, null),
                    new("DisplayName", "Display Name (optional)", PluginConfigFieldType.Text, false, false, "Reeve", null),
                    new("AvatarUrl", "Avatar URL (optional)", PluginConfigFieldType.Text, false, false, null, null),
                ],
                description: "Enter your Discord webhook URL and optional appearance settings.",
                allowBack: true));

        private static ConfigFlowResult HandleFormStep(IReadOnlyDictionary<string, object?> answers)
        {
            var webhookUrl = answers.TryGetValue("WebhookUrl", out var u) ? u?.ToString()?.Trim() : null;
            if (string.IsNullOrEmpty(webhookUrl))
                return new ConfigFlowResult.Retry("Webhook URL is required.");
            if (!WebhookUrlRegex.IsMatch(webhookUrl))
                return new ConfigFlowResult.Retry(
                    "The URL doesn't look like a Discord webhook URL. It should start with https://discord.com/api/webhooks/ followed by the webhook id and token.");
            return new ConfigFlowResult.NextStep(ConfigFlowStep.Validate(
                id: "step-validate",
                title: "Verifying Webhook",
                description: "Verifying the webhook URL with Discord. This may take a moment."));
        }

        private async Task<ConfigFlowResult> HandleValidateStepAsync(ConfigFlowContext context, CancellationToken ct)
        {
            if (!context.PriorStepAnswers.TryGetValue("step-form", out var formAnswers))
                return new ConfigFlowResult.Error("Form step answers are missing. Please restart the flow.");
            var webhookUrl = formAnswers.TryGetValue("WebhookUrl", out var u) ? u?.ToString() : null;
            if (string.IsNullOrEmpty(webhookUrl))
                return new ConfigFlowResult.Error("Webhook URL is missing from prior step. Please restart the flow.");
            var displayName = formAnswers.TryGetValue("DisplayName", out var dn) ? dn?.ToString()?.Trim() : null;
            var avatarUrl = formAnswers.TryGetValue("AvatarUrl", out var av) ? av?.ToString()?.Trim() : null;

            using var httpClient = httpClientFactory is not null
                ? httpClientFactory.CreateClient("DiscordWebhook")
                : (context.HostServices.TryGet<IHttpEgress>()
                        ?? throw new InvalidOperationException("Discord Webhook plugin requires the 'http.outbound' capability."))
                    .CreateHttpClient(new PluginHttpClientOptions { Timeout = TimeSpan.FromSeconds(5) });
            using var response = await httpClient.GetAsync(webhookUrl, ct);
            if (response.IsSuccessStatusCode)
            {
                var finalConfig = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["WebhookUrl"] = webhookUrl,
                    ["DisplayName"] = string.IsNullOrEmpty(displayName) ? "Reeve" : displayName,
                };
                if (!string.IsNullOrEmpty(avatarUrl))
                    finalConfig["AvatarUrl"] = avatarUrl;
                return new ConfigFlowResult.Finish(finalConfig);
            }

            var discordMessage = await TryExtractDiscordErrorAsync(response);
            return new ConfigFlowResult.Retry(
                $"Discord rejected the webhook (HTTP {(int)response.StatusCode}). " +
                (string.IsNullOrEmpty(discordMessage) ? "Please check the URL and try again." : $"Discord says: {discordMessage}"));
        }

        private static async Task<string?> TryExtractDiscordErrorAsync(HttpResponseMessage response)
        {
            try
            {
                var body = await response.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(body))
                    return null;
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
            }
            catch
            {
                return null;
            }
        }
    }
}


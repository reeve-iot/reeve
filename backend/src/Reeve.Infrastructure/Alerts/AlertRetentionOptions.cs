using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Alerts;

public sealed class AlertRetentionOptions
{
    public const string SectionName = "Alerts";
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);
    public TimeSpan Retention { get; set; } = DefaultRetention;
}

public sealed class AlertRetentionOptionsValidator : IValidateOptions<AlertRetentionOptions>
{
    public ValidateOptionsResult Validate(string? name, AlertRetentionOptions options) =>
        options.Retention < TimeSpan.FromDays(1) || options.Retention > TimeSpan.FromDays(3650)
            ? ValidateOptionsResult.Fail("Alert retention must be between 1 and 3650 days.")
            : ValidateOptionsResult.Success;
}

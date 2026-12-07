using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Configuration;

public sealed class TlsOptions
{
    public const string SectionName = "Tls";
    public const int MaximumBytes = TrustedCaBundle.MaximumBytes;

    public string? TrustedCaCertificates { get; set; }

    public static string Normalize(string? value) => TrustedCaBundle.Normalize(value);

    public static X509Certificate2Collection LoadCertificates(string? value)
    {
        var certificates = new X509Certificate2Collection();
        var delivered = Normalize(value);
        if (delivered.Length > 0)
        {
            certificates.ImportFromPem(delivered.Replace("\\n", "\n", StringComparison.Ordinal));
        }

        return certificates;
    }
}

public sealed class TlsOptionsValidator : IValidateOptions<TlsOptions>
{
    public ValidateOptionsResult Validate(string? name, TlsOptions options)
    {
        try
        {
            _ = TlsOptions.Normalize(options.TrustedCaCertificates);
            return ValidateOptionsResult.Success;
        }
        catch (InvalidOperationException ex)
        {
            return ValidateOptionsResult.Fail(ex.Message);
        }
    }
}

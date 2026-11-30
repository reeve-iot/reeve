using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class TlsOptionsTests
{
    [Fact]
    public void Normalizes_newlines_and_accepts_any_valid_certificate()
    {
        var pem = CreateCertificate(false).Replace("\n", "\\n", StringComparison.Ordinal);

        var normalized = TlsOptions.Normalize(pem);

        normalized.Should().Contain("\\n").And.NotContain("\n");
    }

    [Fact]
    public void Accepts_multiple_certificates_and_crlf_input()
    {
        var pem = CreateCertificate(true).Replace("\n", "\r\n", StringComparison.Ordinal);

        var normalized = TlsOptions.Normalize(pem + "\r\n" + pem);

        normalized.Split("-----BEGIN CERTIFICATE-----", StringSplitOptions.None).Should().HaveCount(3);
    }

    [Fact]
    public void Refuses_text_outside_certificate_blocks_without_echoing_it()
    {
        var secretText = "operator-private-input";
        var act = () => TlsOptions.Normalize(CreateCertificate(true) + secretText);

        act.Should().Throw<InvalidOperationException>().WithMessage("*block 2*").And.Message.Should().NotContain(secretText);
    }

    [Fact]
    public void Valid_oversized_certificates_fail_the_normalized_size_limit()
    {
        var pem = CreateCertificate(true);
        var bundle = string.Join("\n", Enumerable.Repeat(pem, 900));

        var act = () => TlsOptions.Normalize(bundle);

        act.Should().Throw<InvalidOperationException>().WithMessage("*64 KiB*");
    }

    [Fact]
    public async Task Invalid_configuration_fails_host_start_validation()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tls:TrustedCaCertificates"] = "not a certificate",
        }).Build();
        var services = new ServiceCollection();
        services.AddOptions<TlsOptions>()
            .Bind(config.GetSection(TlsOptions.SectionName))
            .Services.AddSingleton<IValidateOptions<TlsOptions>, TlsOptionsValidator>();
        services.AddOptions<TlsOptions>().ValidateOnStart();
        using var provider = services.BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        await act.Should().ThrowAsync<OptionsValidationException>();
    }

    private static ServiceProvider Host(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHostTlsTrust(config);
        services.AddSingleton<IValidateOptions<TlsOptions>, TlsOptionsValidator>();
        services.AddOptions<TlsOptions>().ValidateOnStart();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_ca_under_the_tls_name_is_trusted()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        using var provider = Host(new() { ["Tls:TrustedCaCertificates"] = ca.Pem });

        var accepted = await server.ConnectAsync("localhost", provider.GetRequiredService<IHostTlsTrust>().ValidationCallback);

        accepted.Should().BeTrue();
    }

    [Fact]
    public void Loaded_certificates_are_the_ones_in_the_escaped_delivery_form()
    {
        var first = CreateCertificate(true);
        var second = CreateCertificate(true);

        var loaded = TlsOptions.LoadCertificates(first.Replace("\n", "\\n", StringComparison.Ordinal) + second.Replace("\n", "\\n", StringComparison.Ordinal));

        loaded.Should().HaveCount(2);
    }

    [Fact]
    public void Errors_name_the_tls_setting()
    {
        var act = () => TlsOptions.Normalize("not pem");

        act.Should().Throw<InvalidOperationException>().WithMessage("*Tls__TrustedCaCertificates*");
    }

    private static string CreateCertificate(bool ca)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Reeve test", key, HashAlgorithmName.SHA256);
        if (ca)
        {
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        }
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.ExportCertificatePem();
    }
}

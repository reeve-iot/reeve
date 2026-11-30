using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Api.Tests.Configuration;

public sealed class ManagedBootRefusalTests
{
    private readonly StringWriter error = new();

    private static IConfiguration Capabilities(string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Managed:Capabilities:CSharpScripting"] = value }).Build();

    private int? Exited { get; set; }

    private void Exit(int code) => Exited = code;

    private string[] Lines => error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void An_invalid_capabilities_section_is_a_one_line_refusal_with_a_configuration_exit_code()
    {
        ManagedBootRefusal.Guard(() => new ServiceCollection().AddDeploymentCapabilities(Capabilities("maybe")), error, exitsProcess: true, Exit);

        Exited.Should().Be(ManagedBootRefusal.ExitCode).And.NotBe(0);
        Lines.Should().ContainSingle().Which.Should().Contain("Managed:Capabilities").And.Contain("CSharpScripting");
    }

    [Fact]
    public void A_valid_capabilities_section_is_not_refused()
    {
        ManagedBootRefusal.Guard(() => new ServiceCollection().AddDeploymentCapabilities(Capabilities("false")), error, exitsProcess: true, Exit);

        Exited.Should().BeNull();
        error.ToString().Should().BeEmpty();
    }

    [Fact]
    public void A_broken_managed_directory_at_start_is_a_one_line_refusal_with_the_configuration_exit_code()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "a.json"), "{ \"Managed\": { \"Lim");
        var configuration = new ConfigurationManager();
        configuration["Managed:Directory"] = directory.Path;

        ManagedBootRefusal.Guard(() => configuration.AddManagedDirectory(), error, exitsProcess: true, Exit);

        Exited.Should().Be(ManagedBootRefusal.ExitCode);
        Lines.Should().ContainSingle().Which.Should().Contain("a.json");
    }

    [Fact]
    public void A_missing_managed_directory_at_start_is_refused_the_same_way()
    {
        var configuration = new ConfigurationManager();
        var missing = Path.Combine(Path.GetTempPath(), "reeve-missing-" + Guid.NewGuid().ToString("N"));
        configuration["Managed:Directory"] = missing;

        ManagedBootRefusal.Guard(() => configuration.AddManagedDirectory(), error, exitsProcess: true, Exit);

        Exited.Should().Be(ManagedBootRefusal.ExitCode);
        Lines.Should().ContainSingle().Which.Should().Contain(missing);
    }

    [Fact]
    public void A_refusal_under_an_in_process_test_host_throws_instead_of_ending_the_process()
    {
        var refusal = new ManagedConfigurationException("capabilities", "Capabilities", ["CSharpScripting must be true or false"]);

        var refuse = () => ManagedBootRefusal.Refuse(refusal, error, exitsProcess: false, Exit);

        refuse.Should().Throw<ManagedConfigurationException>();
        Exited.Should().BeNull();
        ManagedBootRefusal.ExitsProcess(watchdogEnabled: false).Should().BeFalse();
        ManagedBootRefusal.ExitsProcess(watchdogEnabled: true).Should().BeTrue();
    }

    [Fact]
    public void A_refusal_wrapped_by_the_host_is_still_found()
    {
        var inner = new ManagedConfigurationException("capabilities", "Capabilities", ["CSharpScripting must be true or false"]);

        ManagedBootRefusal.Find(new AggregateException(new InvalidOperationException("startup failed", inner))).Should().BeSameAs(inner);
    }

    [Fact]
    public void Any_other_failure_is_not_a_managed_refusal()
    {
        var thrown = () => ManagedBootRefusal.Guard(() => throw new InvalidOperationException("boom"), error, exitsProcess: true, Exit);

        thrown.Should().Throw<InvalidOperationException>();
        Exited.Should().BeNull();
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("reeve-boot-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}

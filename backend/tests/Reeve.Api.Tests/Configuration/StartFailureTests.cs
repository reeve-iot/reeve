using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Api.Tests.Configuration;

public sealed class StartFailureTests
{
    private readonly StringWriter error = new();

    private static IConfiguration Capabilities(string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Managed:Capabilities:CSharpScripting"] = value }).Build();

    private string[] Lines => error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    private int Report(Action start) => StartFailure.Report(start.Should().Throw<Exception>().Which, error);

    [Fact]
    public void An_invalid_capabilities_section_is_a_one_line_refusal_with_a_configuration_exit_code()
    {
        Report(() => new ServiceCollection().AddDeploymentCapabilities(Capabilities("maybe"))).Should().Be(ManagedBootRefusal.ExitCode);

        Lines.Should().ContainSingle().Which.Should()
            .StartWith("[managed] Refusing to start: ").And.Contain("Managed:Capabilities").And.Contain("CSharpScripting");
    }

    [Fact]
    public void A_broken_managed_directory_at_start_is_a_one_line_refusal_with_the_configuration_exit_code()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "a.json"), "{ \"Managed\": { \"Lim");
        var configuration = new ConfigurationManager();
        configuration["Managed:Directory"] = directory.Path;

        Report(() => configuration.AddManagedDirectory()).Should().Be(ManagedBootRefusal.ExitCode);

        Lines.Should().ContainSingle().Which.Should().Contain("a.json");
    }

    [Fact]
    public void A_missing_managed_directory_at_start_is_refused_the_same_way()
    {
        var configuration = new ConfigurationManager();
        var missing = Path.Combine(Path.GetTempPath(), "reeve-missing-" + Guid.NewGuid().ToString("N"));
        configuration["Managed:Directory"] = missing;

        Report(() => configuration.AddManagedDirectory()).Should().Be(ManagedBootRefusal.ExitCode);

        Lines.Should().ContainSingle().Which.Should().Contain(missing);
    }

    [Fact]
    public void A_refusal_wrapped_by_the_host_is_still_found()
    {
        var inner = new ManagedConfigurationException("capabilities", "Capabilities", ["CSharpScripting must be true or false"]);

        StartFailure.Report(new AggregateException(new InvalidOperationException("startup failed", inner)), error)
            .Should().Be(ManagedBootRefusal.ExitCode);

        Lines.Should().ContainSingle().Which.Should().Contain("CSharpScripting");
    }

    [Fact]
    public void Any_other_failure_is_one_line_with_its_type_and_message()
    {
        StartFailure.Report(new InvalidOperationException("boom\nand more"), error).Should().Be(StartFailure.ExitCode);

        Lines.Should().Equal("[start] InvalidOperationException: boom and more");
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

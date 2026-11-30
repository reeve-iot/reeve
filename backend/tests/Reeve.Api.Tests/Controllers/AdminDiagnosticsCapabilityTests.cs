using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Diagnostics;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration.Managed;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class AdminDiagnosticsCapabilityTests
{
    private static AdminDiagnosticsController Controller(IDeploymentCapabilities capabilities)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(Environments.Development);
        return new AdminDiagnosticsController(environment, new DiagnosticsLogBuffer(), capabilities);
    }

    [Fact]
    public void Logs_are_refused_while_diagnostic_logs_is_off()
    {
        var controller = Controller(DeploymentCapabilities.Off(CapabilitySwitches.DiagnosticLogs));

        var refused = () => controller.GetLogs();

        refused.Should().Throw<CapabilitySwitchedOffException>()
            .Which.Capability.Should().Be(CapabilitySwitches.DiagnosticLogs.Capability);
    }

    [Fact]
    public void Logs_are_served_while_diagnostic_logs_is_on()
    {
        var result = Controller(DeploymentCapabilities.All).GetLogs();

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DiagnosticsLogResponse>();
    }
}

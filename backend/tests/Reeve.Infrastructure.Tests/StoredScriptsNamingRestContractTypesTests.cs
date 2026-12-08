using AwesomeAssertions;
using System.Net.Http;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using ReeveWorkflow.Abstractions;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Scripting;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class StoredScriptsNamingRestContractTypesTests
{
    public static TheoryData<string, string> Scripts() => new()
    {
        { "TypedDeviceSummaryResponse", "TypedDeviceSummaryResponse first = (await Host.ListDevicesAsync()).First();" },
        { "TypedDeviceDetailResponse", "TypedDeviceDetailResponse detail = await Host.GetDeviceAsync(System.Guid.NewGuid());" },
        { "DeviceHistoryQuery", "var history = await Host.GetDeviceHistoryAsync(System.Guid.NewGuid(), new DeviceHistoryQuery());" },
        { "SceneSummaryResponse", "SceneSummaryResponse scene = (await Host.GetScenesAsync()).First();" },
    };

    public static TheoryData<string, string> SdkEquivalents() => new()
    {
        { "DeviceSummary", "if ((int)Input[\"guard\"] > 0) { DeviceSummary first = (await Host.ListDevicesAsync()).First(); }" },
        { "DeviceDetail", "if ((int)Input[\"guard\"] > 0) { DeviceDetail detail = await Host.GetDeviceAsync(System.Guid.NewGuid()); }" },
        { "DeviceHistoryFilter", "if ((int)Input[\"guard\"] > 0) { var history = await Host.GetDeviceHistoryAsync(System.Guid.NewGuid(), new DeviceHistoryFilter()); }" },
        { "SceneSummary", "if ((int)Input[\"guard\"] > 0) { SceneSummary scene = (await Host.GetScenesAsync()).First(); }" },
    };

    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task A_stored_script_naming_a_rest_type_is_refused_by_the_block_with_a_diagnostic_that_names_the_type(string typeName, string code)
    {
        var act = () => Run(code);

        var refusal = (await act.Should().ThrowAsync<CSharpScriptCompilationException>()).Which;
        var errors = refusal.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        errors.Should().Contain(d => d.Id == "CS0029" || d.Id == "CS1503");
        errors.Should().Contain(d => d.GetMessage().Contains(typeName));
    }

    [Theory]
    [MemberData(nameof(SdkEquivalents))]
    public async Task The_same_script_written_with_the_sdk_record_runs_through_the_block(string typeName, string code)
    {
        var outputs = await Run(code);

        outputs.Should().BeEmpty(typeName);
    }

    private static async Task<IReadOnlyDictionary<string, object?>> Run(string code)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<Reeve.Application.Devices.IDeviceService>());
        services.AddSingleton(Substitute.For<IHttpClientFactory>());
        services.AddSingleton<CSharpScriptCompiler>();
        services.AddSingleton<IScriptHostServicesFactory>(provider => new ScriptHostServicesFactory(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IHttpClientFactory>()));
        using var provider = services.BuildServiceProvider();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = Substitute.For<ILogger>(),
            Services = provider,
        };
        var inputs = new Dictionary<string, object?> { ["Code"] = code, ["guard"] = 0 };

        return await new CSharpScriptBlock().ExecuteAsync(inputs, context, CancellationToken.None);
    }
}

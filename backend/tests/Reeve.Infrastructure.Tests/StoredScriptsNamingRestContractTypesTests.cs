using AwesomeAssertions;
using Microsoft.CodeAnalysis;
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
        { "DeviceSummary", "DeviceSummary first = (await Host.ListDevicesAsync()).First();" },
        { "DeviceDetail", "DeviceDetail detail = await Host.GetDeviceAsync(System.Guid.NewGuid());" },
        { "DeviceHistoryFilter", "var history = await Host.GetDeviceHistoryAsync(System.Guid.NewGuid(), new DeviceHistoryFilter());" },
        { "SceneSummary", "SceneSummary scene = (await Host.GetScenesAsync()).First();" },
    };

    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task A_stored_script_naming_a_rest_type_fails_to_compile_with_an_error_that_names_the_type(string typeName, string code)
    {
        using var compiler = new CSharpScriptCompiler();

        var result = await compiler.CompileAsync(code);

        result.Success.Should().BeFalse();
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Should().Contain(d => d.GetMessage().Contains(typeName));
        var refusal = new CSharpScriptCompilationException(result.Diagnostics);
        refusal.Message.Should().Contain(typeName);
    }

    [Theory]
    [MemberData(nameof(SdkEquivalents))]
    public async Task The_same_script_written_with_the_sdk_record_compiles(string typeName, string code)
    {
        using var compiler = new CSharpScriptCompiler();

        var result = await compiler.CompileAsync(code);

        result.Success.Should().BeTrue(typeName);
    }
}

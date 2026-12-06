using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public class CSharpScriptCompilerTests
{
    private readonly CSharpScriptCompiler _compiler = new();
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly IScriptHostServices _host = Substitute.For<IScriptHostServices>();

    [Fact]
    public async Task CompileAsync_WithValidCode_ShouldSucceed()
    {
        var code = "Output[\"result\"] = (int)Input[\"a\"] + (int)Input[\"b\"];";

        var result = await _compiler.CompileAsync(code);

        result.Success.Should().BeTrue();
        result.CodeHash.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CompileAsync_WithInvalidCode_ShouldFail()
    {
        var code = "This is not C# code;";

        var result = await _compiler.CompileAsync(code);

        result.Success.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task CompileAsync_WithEmptyCode_ShouldFail()
    {
        var code = "";

        var result = await _compiler.CompileAsync(code);

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_ShouldModifyOutput()
    {
        var code = "Output[\"result\"] = (int)Input[\"a\"] + (int)Input[\"b\"];";
        var compilationResult = await _compiler.CompileAsync(code);

        var input = new Dictionary<string, object?> { { "a", 10 }, { "b", 20 } };
        var output = new Dictionary<string, object?>();
        var context = new CSharpScriptContext
        {
            Input = input,
            Output = output,
            Logger = _logger,
            Host = _host,
            CancellationToken = CancellationToken.None
        };

        await CSharpScriptCompiler.ExecuteAsync(compilationResult, context);

        output["result"].Should().Be(30);
    }

    [Fact]
    public async Task ExecuteAsync_WithRuntimeError_ShouldThrow()
    {
        var code = "throw new System.Exception(\"Boom!\");";
        var compilationResult = await _compiler.CompileAsync(code);

        var context = new CSharpScriptContext
        {
            Input = new Dictionary<string, object?>(),
            Output = new Dictionary<string, object?>(),
            Logger = _logger,
            Host = _host,
            CancellationToken = CancellationToken.None
        };

        await _compiler.Awaiting(c => CSharpScriptCompiler.ExecuteAsync(compilationResult, context))
                      .Should().ThrowAsync<CSharpScriptExecutionException>();
    }

    [Fact]
    public async Task ExecuteAsync_WithCommentOnlyScript_RunsAsNoOp()
    {
        var compilationResult = await _compiler.CompileAsync("// nothing to do yet");
        var output = new Dictionary<string, object?>();
        var context = new CSharpScriptContext
        {
            Input = new Dictionary<string, object?>(),
            Output = output,
            Logger = _logger,
            Host = _host,
            CancellationToken = CancellationToken.None
        };

        compilationResult.Success.Should().BeTrue();
        await _compiler.Awaiting(c => CSharpScriptCompiler.ExecuteAsync(compilationResult, context)).Should().NotThrowAsync();
        output.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_RunsEveryCompiledScript_AfterTheCacheHasFilledUp()
    {
        using var compiler = new CSharpScriptCompiler(4);
        const int scripts = 12;
        var compiled = new List<ScriptCompilationResult>();
        for (var i = 0; i < scripts; i++)
        {
            compiled.Add(await compiler.CompileAsync($"Output[\"i\"] = {i};"));
        }

        for (var i = 0; i < scripts; i++)
        {
            var output = new Dictionary<string, object?>();
            await CSharpScriptCompiler.ExecuteAsync(compiled[i], Context(output));
            output["i"].Should().Be(i, "a script that compiled must run, whatever the cache kept");
        }
    }

    [Fact]
    public async Task CompileAsync_RefusesAReferenceDirective_EvenToALoadableFile()
    {
        var file = typeof(CSharpScriptCompilerTests).Assembly.Location;

        var result = await _compiler.CompileAsync($"#r \"{file}\"\nOutput[\"a\"] = 1;");

        result.Success.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Severity == DiagnosticSeverity.Error
            && d.Location.GetLineSpan().StartLinePosition.Line == 0, "the error must point at the directive");
    }

    [Fact]
    public async Task CompileAsync_RefusesAReferenceDirective_InALoadedScriptFile()
    {
        var loaded = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"reeve-script-{Guid.NewGuid():N}.csx");
        await System.IO.File.WriteAllTextAsync(loaded, $"#r \"{typeof(CSharpScriptCompilerTests).Assembly.Location}\"\n");
        try
        {
            var result = await _compiler.CompileAsync($"#load \"{loaded}\"\nOutput[\"a\"] = 1;");

            result.Success.Should().BeFalse("a #r arriving through #load is still a #r");
        }
        finally
        {
            System.IO.File.Delete(loaded);
        }
    }

    private CSharpScriptContext Context(Dictionary<string, object?> output) => new()
    {
        Input = new Dictionary<string, object?>(),
        Output = output,
        Logger = _logger,
        Host = _host,
        CancellationToken = CancellationToken.None
    };

    [Fact]
    public async Task CompileAsync_ShouldCacheCompiledScripts()
    {
        var code = "var x = 1;";

        var result1 = await _compiler.CompileAsync(code);
        var result2 = await _compiler.CompileAsync(code);

        result1.CodeHash.Should().Be(result2.CodeHash);
        _compiler.CompileCount.Should().Be(1);
    }

    [Fact]
    public async Task CompileAsync_EvictsLeastRecentlyUsedScriptAtCapacity()
    {
        using var compiler = new CSharpScriptCompiler(3);

        for (var i = 0; i < 3; i++)
            (await compiler.CompileAsync($"Output[\"v\"] = {i};")).Success.Should().BeTrue();

        for (var i = 0; i < 3; i++)
            (await compiler.CompileAsync($"Output[\"v\"] = {i};")).Success.Should().BeTrue();
        compiler.CompileCount.Should().Be(3);

        (await compiler.CompileAsync("Output[\"v\"] = 0;")).Success.Should().BeTrue();
        (await compiler.CompileAsync("Output[\"v\"] = 3;")).Success.Should().BeTrue();

        var afterInsert = compiler.CompileCount;
        (await compiler.CompileAsync("Output[\"v\"] = 0;")).Success.Should().BeTrue();
        compiler.CompileCount.Should().Be(afterInsert);
        (await compiler.CompileAsync("Output[\"v\"] = 1;")).Success.Should().BeTrue();
        compiler.CompileCount.Should().Be(afterInsert + 1);
    }

    [Fact]
    public async Task ExecuteAsync_EvictedScriptRemainsUsableWhileCallerHoldsResult()
    {
        using var compiler = new CSharpScriptCompiler(1);
        var held = await compiler.CompileAsync("Output[\"matched\"] = System.Text.RegularExpressions.Regex.IsMatch(\"abc\", \"b\");");
        (await compiler.CompileAsync("Output[\"other\"] = true;")).Success.Should().BeTrue();

        var output = new Dictionary<string, object?>();
        await CSharpScriptCompiler.ExecuteAsync(held, Context(output));

        output["matched"].Should().Be(true);
    }

    [Fact]
    public async Task CompileAsync_EditedScriptCompilesAgain()
    {
        using var compiler = new CSharpScriptCompiler();

        var first = await compiler.CompileAsync("Output[\"v\"] = 1;");
        var second = await compiler.CompileAsync("Output[\"v\"] = 2;");

        compiler.CompileCount.Should().Be(2);
        var firstOutput = new Dictionary<string, object?>();
        await CSharpScriptCompiler.ExecuteAsync(first, Context(firstOutput));
        firstOutput["v"].Should().Be(1);
        var secondOutput = new Dictionary<string, object?>();
        await CSharpScriptCompiler.ExecuteAsync(second, Context(secondOutput));
        secondOutput["v"].Should().Be(2);
    }

    [Fact]
    public async Task CompileAsync_W9EmergencyScriptBody_ShouldSucceed()
    {
        const string w9ScriptBody =
            "await Host.ActivateSceneAsync((System.Guid)Input[\"Scene\"], CancellationToken);\n" +
            "Output[\"Summary\"] = \"Leak response: scene activated.\";";

        var result = await _compiler.CompileAsync(w9ScriptBody);

        result.Success.Should().BeTrue(
            because: "the seed script must compile against the real CSharpScriptEnvironment; " +
                     "Services.GetRequiredService<ISceneService>() is no longer a script global — use Host.ActivateSceneAsync(...)");
    }
}

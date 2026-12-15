using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class CSharpScriptBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (!inputs.TryGetValue("Code", out var codeObj) || codeObj is not string code || string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("Code is required and must be a non-empty string.");
        }

        var compiler = context.Services.GetRequiredService<CSharpScriptCompiler>();
        var compilationResult = await compiler.CompileAsync(code, cancellationToken);

        if (!compilationResult.Success)
        {
            throw new CSharpScriptCompilationException(compilationResult.Diagnostics);
        }

        var hostFactory = context.Services.GetRequiredService<IScriptHostServicesFactory>();
        var httpCallRecorder = context.Services.GetService<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder>();
        var host = hostFactory.Create(context.UserId, context.ExecutionId, context.Logger, cancellationToken, httpCallRecorder);

        var outputs = new Dictionary<string, object?>();
        var scriptContext = new CSharpScriptContext
        {
            Input = inputs.Where(kvp => kvp.Key != "Code" && kvp.Key != "InputPorts" && kvp.Key != "OutputPorts")
                          .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            Output = outputs,
            Logger = context.Logger,
            Host = host,
            CancellationToken = cancellationToken
        };

        await CSharpScriptCompiler.ExecuteAsync(compilationResult, scriptContext, cancellationToken);

        return outputs;
    }
}

public sealed class CSharpScriptBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => WorkflowScriptingSwitch.ScriptBlockTypeId;
    public string DisplayName => "C# Script";
    public string Description => "Executes custom C# code with dynamic inputs and outputs.";
    public string Category => "Scripting";
    public bool IsIdempotent => false;

    public bool HasDynamicPorts => true;

    public bool IsPrivileged => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("Code", "C# Code", ConfigFieldType.Code, Required: true,
            Description: "The C# script to execute. Use Input[] to read inputs and Output[] to write outputs."),
        new BlockConfigFieldDefinition("InputPorts", "Input Ports", ConfigFieldType.String, Required: false),
        new BlockConfigFieldDefinition("OutputPorts", "Output Ports", ConfigFieldType.String, Required: false)
    ];

    public IWorkflowBlockPlugin Create() => new CSharpScriptBlock();
}

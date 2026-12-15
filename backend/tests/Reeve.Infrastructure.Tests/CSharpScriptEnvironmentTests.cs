using System;
using Reeve.Infrastructure.Configuration.Managed;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.PluginAbstractions;
using CSharpScriptEnvironment = Reeve.Infrastructure.Automations.Scripting.CSharpScriptEnvironment;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class CSharpScriptEnvironmentTests
{
    [Fact]
    public async Task Compiler_uses_environment_references_and_imports_to_compile_a_Host_script()
    {
        using var compiler = new CSharpScriptCompiler();
        const string code = """
            var devices = await Host.ListDevicesAsync(CancellationToken);
            DeviceSummary? first = devices.FirstOrDefault();
            Output["count"] = devices.Count;
            """;

        var result = await compiler.CompileAsync(code);

        result.Success.Should().BeTrue("the script uses Host (PluginAbstractions) + Contracts DTOs + LINQ, "
            + "all of which come from CSharpScriptEnvironment's references/imports");
    }

    [Fact]
    public void Environment_references_and_imports_match_exact_expected_sets()
    {
        var expectedAssemblies = new HashSet<string>(StringComparer.Ordinal)
        {
            "Reeve.PluginAbstractions",
            "System.Text.Json",
            "Microsoft.CSharp",
            "Reeve.Contracts",
            "Reeve.Api.Contracts",
        };

        var actualAssemblies = CSharpScriptEnvironment.ReferencedAssemblies
            .Select(a => a.GetName().Name!)
            .ToHashSet(StringComparer.Ordinal);

        actualAssemblies.Should().BeEquivalentTo(expectedAssemblies,
            "removing a referenced assembly silently breaks scripts that use its types — "
            + "update this assertion deliberately when adding/removing a reference");

        var expectedImports = new HashSet<string>(StringComparer.Ordinal)
        {
            "System",
            "System.Collections.Generic",
            "System.Linq",
            "System.Threading",
            "System.Threading.Tasks",
            "System.Text.Json",
            "Reeve.PluginAbstractions",
            "Reeve.Contracts",
            "Reeve.Contracts.Devices.Canonical",
            "Reeve.Contracts.Devices",
            "Reeve.Contracts.Scenes",
            "Reeve.Contracts.Household",
            "Reeve.Contracts.Automations",
        };

        var actualImports = CSharpScriptEnvironment.Imports.ToHashSet(StringComparer.Ordinal);

        actualImports.Should().BeEquivalentTo(expectedImports,
            "removing an import forces script authors to add `using` directives — "
            + "update this assertion deliberately when adding/removing an import");
    }

    [Fact]
    public void Globals_descriptor_names_exactly_match_the_public_properties_of_CSharpScriptContext()
    {
        var actualGlobalNames = typeof(CSharpScriptContext)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var descriptorNames = CSharpScriptEnvironment.Globals
            .Select(g => g.Name)
            .ToHashSet(StringComparer.Ordinal);

        descriptorNames.Should().BeEquivalentTo(actualGlobalNames,
            "every script global must have a cheatsheet descriptor and vice versa — adding/removing a global "
            + "without updating CSharpScriptEnvironment.Globals must fail the build");
    }

    [Fact]
    public void Globals_descriptors_are_fully_populated()
    {
        foreach (var global in CSharpScriptEnvironment.Globals)
        {
            global.Name.Should().NotBeNullOrWhiteSpace();
            global.TypeName.Should().NotBeNullOrWhiteSpace();
            global.Description.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void Host_surface_lists_every_public_member_of_IScriptHostServices()
    {
        var properties = typeof(IScriptHostServices)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name);

        var propertyAccessors = typeof(IScriptHostServices)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(p => p.GetAccessors())
            .Select(a => a.Name)
            .ToHashSet(StringComparer.Ordinal);

        var methods = typeof(IScriptHostServices)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => !propertyAccessors.Contains(m.Name))
            .Select(m => m.Name);

        var expected = properties.Concat(methods).ToHashSet(StringComparer.Ordinal);

        var surfaceNames = CSharpScriptHostSurface.GetMembers()
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        surfaceNames.Should().BeEquivalentTo(expected,
            "the reflected Host cheatsheet must cover exactly the public surface of IScriptHostServices");
    }

    [Fact]
    public void Every_Host_member_has_a_ScriptApiDoc_attribute_with_non_empty_description()
    {
        var type = typeof(IScriptHostServices);
        var descriptionByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var attr = property.GetCustomAttribute<ScriptApiDocAttribute>();
            if (attr is not null)
                descriptionByName[property.Name] = attr.Description;
        }
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            var attr = method.GetCustomAttribute<ScriptApiDocAttribute>();
            if (attr is not null)
                descriptionByName[method.Name] = attr.Description;
        }

        foreach (var member in CSharpScriptHostSurface.GetMembers())
        {
            descriptionByName
                .Should().ContainKey(member.Name,
                    $"a new IScriptHostServices member '{member.Name}' must be annotated with "
                    + "[ScriptApiDoc(\"...\")] or the build fails");

            descriptionByName[member.Name]
                .Should().NotBeNullOrWhiteSpace(
                    $"[ScriptApiDoc] description for '{member.Name}' must not be empty");
        }
    }

    [Fact]
    public void Host_signatures_are_readable_and_short_typed()
    {
        var members = CSharpScriptHostSurface.GetMembers();

        var control = members.Single(m => m.Name == "ControlDeviceAsync");
        control.Signature.Should().Be(
            "Task<DeviceCommandResult> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command)");

        var list = members.Single(m => m.Name == "ListDevicesAsync");
        list.Signature.Should().Be("Task<IReadOnlyCollection<DeviceSummary>> ListDevicesAsync()");

        members.Should().NotBeEmpty().And.OnlyContain(m => !m.Signature.Contains("Reeve.") && !m.Signature.Contains("ReeveWorkflow."));
        members.Should().NotBeEmpty().And.OnlyContain(m => !m.Signature.Contains("CancellationToken cancellationToken"));
    }

    [Fact]
    public void Host_signatures_render_nullable_reference_type_parameters_with_question_mark()
    {
        var members = CSharpScriptHostSurface.GetMembers();

        var createHttp = members.Single(m => m.Name == "CreateHttpClient");
        createHttp.Signature.Should().Be(
            "HttpClient CreateHttpClient(ScriptHttpClientOptions? options = null)",
            "ScriptHttpClientOptions? is a nullable reference type and must render with ?");

        var sendNotif = members.Single(m => m.Name == "SendNotificationAsync");
        sendNotif.Signature.Should().Contain("string? level = null",
            "string? level is a nullable reference type parameter and must render with ?");
        sendNotif.Signature.Should().Contain("Guid? userId = null",
            "Guid? userId is a nullable value-type parameter and must render with ?");

        var trigger = members.Single(m => m.Name == "TriggerWorkflowAsync");
        trigger.Signature.Should().Contain("IReadOnlyDictionary<string, object?>? inputs = null",
            "the dictionary itself is nullable (?) and its value type is object? — both must render");

        var getHelper = members.Single(m => m.Name == "GetHelperValueAsync");
        getHelper.Signature.Should().StartWith("Task<ScriptHelperValue?>",
            "the return type is Task<ScriptHelperValue?> where ScriptHelperValue is a nullable reference type");

        var listHelpers = members.Single(m => m.Name == "ListHelpersAsync");
        listHelpers.Signature.Should().Contain("Guid? attachedToLogicalDeviceId = null");
    }

    [Fact]
    public async Task GetScriptingMetadataAsync_projects_globals_imports_assemblies_and_host_members()
    {
        var sut = BuildWorkflowService();

        var metadata = await sut.GetScriptingMetadataAsync();

        metadata.Globals.Should().Contain(g => g.Name == "Host");

        metadata.Imports.Should().Contain("Reeve.PluginAbstractions");
        metadata.Imports.Should().Contain("Reeve.Contracts");

        metadata.ReferencedAssemblies.Should().Contain("Reeve.PluginAbstractions");
        metadata.ReferencedAssemblies.Should().Contain("Reeve.Contracts");

        var control = metadata.HostMembers.Should().ContainSingle(m => m.Name == "ControlDeviceAsync").Subject;
        control.Signature.Should().NotBeNullOrWhiteSpace();
        control.Description.Should().NotBeNullOrWhiteSpace();

        var trigger = metadata.HostMembers.Should().ContainSingle(m => m.Name == "TriggerWorkflowAsync").Subject;
        trigger.Signature.Should().NotBeNullOrWhiteSpace();
        trigger.Description.Should().NotBeNullOrWhiteSpace();
    }

    private static WorkflowService BuildWorkflowService()
    {
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Reeve.Infrastructure.Persistence.ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var db = new Reeve.Infrastructure.Persistence.ReeveDbContext(options);
        var clock = Substitute.For<ISystemClock>();
        var auditWriter = Substitute.For<IAuditWriter>();

        var blocks = new WorkflowBlockRegistry([], []);
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, new TriggerPluginRegistry([], []), auditWriter, modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }
}

using AwesomeAssertions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class PluginFailureTextTests
{
    private const string ServerPath = "/srv/reeve/plugins/acme/Dep.Library.dll";

    public static TheoryData<Exception, string> LoadFailures => new()
    {
        {
            new BadImageFormatException($"Bad IL format. The format of the file '{ServerPath}' is invalid.", ServerPath),
            "BadImageFormatException: Dep.Library.dll"
        },
        {
            new FileLoadException($"Could not load file or assembly '{ServerPath}'. Access is denied.", ServerPath),
            "FileLoadException: Dep.Library.dll"
        },
        {
            new FileNotFoundException(
                "Could not load file or assembly 'Dep.Library, Version=1.2.0.0, Culture=neutral, PublicKeyToken=null'. The system cannot find the file specified.",
                "Dep.Library, Version=1.2.0.0, Culture=neutral, PublicKeyToken=null"),
            "FileNotFoundException: Dep.Library"
        },
        {
            new BadImageFormatException("The format of the file 'C:\\plugins\\acme\\Dep.Library.dll' is invalid.", "C:\\plugins\\acme\\Dep.Library.dll"),
            "BadImageFormatException: Dep.Library.dll"
        },
    };

    [Theory]
    [MemberData(nameof(LoadFailures))]
    public void A_failed_dependency_is_rendered_as_the_exception_type_and_the_simple_name(Exception exception, string expected)
    {
        PluginFailureText.Describe(exception).Should().Be(expected);
        PluginFailureText.MessageOf(exception).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(LoadFailures))]
    public void A_failed_dependency_under_a_wrapper_is_rendered_the_same_way(Exception exception, string expected)
    {
        var wrapped = new TypeInitializationException("Acme.Holder", new InvalidOperationException("outer", exception));

        PluginFailureText.Describe(wrapped).Should().Be(expected);
    }

    [Fact]
    public void A_failed_dependency_without_a_file_name_is_named_by_the_file_its_message_quotes()
    {
        PluginFailureText.Describe(new BadImageFormatException($"Bad IL format. The format of the file '{ServerPath}' is invalid."))
            .Should().Be("BadImageFormatException: Dep.Library.dll");
    }

    [Theory]
    [InlineData("Bad IL format. The format of the file '/srv/bob's plugins/acme/Dep.Library.dll' is invalid.")]
    [InlineData("Could not load file or assembly '/srv/bob's plugins/acme/Dep.Library.dll'. Access is denied.")]
    public void An_apostrophe_in_a_directory_does_not_leak_part_of_it(string message)
    {
        PluginFailureText.Describe(new BadImageFormatException(message)).Should().Be("BadImageFormatException: Dep.Library.dll");
    }

    [Fact]
    public void A_failed_dependency_that_names_no_file_is_rendered_as_the_exception_type_alone()
    {
        PluginFailureText.Describe(new BadImageFormatException("Bad IL format.")).Should().Be("BadImageFormatException");
    }

    [Fact]
    public void Another_exception_keeps_its_type_and_message()
    {
        var exception = new InvalidOperationException("The sensor is offline.");

        PluginFailureText.Describe(exception).Should().Be("InvalidOperationException: The sensor is offline.");
        PluginFailureText.MessageOf(exception).Should().Be("The sensor is offline.");
    }

    [Fact]
    public void A_command_the_plugin_refused_shows_its_message_without_the_exception_type_and_keeps_the_type_as_data()
    {
        var call = PluginFailures.ToCommandException(new InvalidOperationException("The closure is latched. Nothing was sent."));

        call.Code.Should().Be(PluginCallCodes.PluginFailed);
        call.Message.Should().Be("The closure is latched. Nothing was sent.");
        call.Data[PluginCallData.ExceptionType].Should().Be(nameof(InvalidOperationException));
    }

    [Fact]
    public void A_command_with_an_argument_the_plugin_refused_keeps_its_code_and_hides_the_exception_type()
    {
        var call = PluginFailures.ToCommandException(new ArgumentOutOfRangeException(null, "The level is out of range."));

        call.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        call.Message.Should().NotContain(nameof(ArgumentOutOfRangeException));
        call.Data[PluginCallData.ExceptionType].Should().Be(nameof(ArgumentOutOfRangeException));
    }

    [Fact]
    public void A_command_that_is_not_supported_keeps_its_code_and_text()
    {
        var call = PluginFailures.ToCommandException(new NotSupportedException("No such command."));

        call.Code.Should().Be(PluginCallCodes.PluginNotSupported);
        call.Message.Should().Be("No such command.");
    }

    [Theory]
    [MemberData(nameof(LoadFailures))]
    public void A_plugin_failure_over_a_bad_dependency_carries_no_server_path(Exception exception, string expected)
    {
        var call = PluginFailures.ToCallException(exception);

        call.Code.Should().Be(PluginCallCodes.PluginFailed);
        call.Message.Should().Be(expected);
        call.Message.Should().NotContain("/").And.NotContain("\\");
    }

    [Theory]
    [MemberData(nameof(LoadFailures))]
    public void A_registration_that_failed_over_a_bad_dependency_carries_no_server_path(Exception exception, string expected)
    {
        var call = PoolFactoryScan.RegistrationFailed(typeof(PluginFailureTextTests), new InvalidOperationException("outer", exception));

        call.Code.Should().Be(PluginCallCodes.FactoryFailed);
        call.Message.Should().EndWith(expected);
        call.Message.Should().NotContain(ServerPath).And.NotContain("\\");
    }
}

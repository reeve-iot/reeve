using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class StartupOptionsValidationTests
{
    private readonly List<string> calls = [];

    private Task SchemaWork()
    {
        calls.Add("schema");
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_provider_without_a_startup_validator_is_refused()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork);

        await act.Should().ThrowAsync<InvalidOperationException>();
        calls.Should().NotContain("schema");
    }

    [Theory]
    [InlineData(nameof(LambdaOptions))]
    [InlineData(nameof(AnnotatedOptions))]
    [InlineData(nameof(CustomValidatedOptions))]
    public async Task A_failing_synchronous_registration_stops_boot_before_schema_work(string registration)
    {
        var services = new ServiceCollection();
        var failingType = registration switch
        {
            nameof(LambdaOptions) => AddLambda(services, valid: false),
            nameof(AnnotatedOptions) => AddAnnotated(services, valid: false),
            _ => AddCustomValidated(services, valid: false),
        };
        await using var provider = services.BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork);

        (await act.Should().ThrowAsync<OptionsValidationException>()).Which.OptionsType.Should().Be(failingType);
        calls.Should().NotContain("schema");
    }

    [Fact]
    public async Task Every_failing_synchronous_registration_is_reported()
    {
        var services = new ServiceCollection();
        var failingTypes = new[]
        {
            AddLambda(services, valid: false),
            AddAnnotated(services, valid: false),
            AddCustomValidated(services, valid: false),
        };
        await using var provider = services.BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork);

        (await act.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions
            .Should().AllBeOfType<OptionsValidationException>()
            .Which.Select(failure => failure.OptionsType).Should().BeEquivalentTo(failingTypes);
        calls.Should().NotContain("schema");
    }

    [Fact]
    public async Task Valid_registrations_are_validated_before_schema_work_runs()
    {
        var services = new ServiceCollection();
        AddLambda(services, valid: true);
        AddAnnotated(services, valid: true);
        AddCustomValidated(services, valid: true);
        await using var provider = services.BuildServiceProvider();

        await StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork);

        calls.Should().Equal("validate", "schema");
    }

    [Fact]
    public async Task A_custom_asynchronous_validator_does_not_hide_the_ValidateOnStart_registrations()
    {
        var services = new ServiceCollection();
        AddLambda(services, valid: false);
        services.AddSingleton<IAsyncStartupValidator>(new RecordingAsyncValidator(calls, fail: false));
        await using var provider = services.BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork);

        await act.Should().ThrowAsync<OptionsValidationException>();
        calls.Should().NotContain("schema");
    }

    [Fact]
    public async Task A_failing_custom_asynchronous_validator_stops_boot_beside_passing_registrations()
    {
        var services = new ServiceCollection();
        AddLambda(services, valid: true);
        services.AddSingleton<IAsyncStartupValidator>(new RecordingAsyncValidator(calls, fail: true));
        await using var provider = services.BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork);

        await act.Should().ThrowAsync<OptionsValidationException>();
        calls.Should().Equal("custom");
    }

    [Fact]
    public async Task A_synchronous_only_startup_validator_is_refused()
    {
        var services = new ServiceCollection();
        AddLambda(services, valid: true);
#pragma warning disable SYSLIB0066
        services.AddSingleton<IStartupValidator>(new SyncOnlyValidator());
#pragma warning restore SYSLIB0066
        await using var provider = services.BuildServiceProvider();

        var act = () => StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork);

        await act.Should().ThrowAsync<InvalidOperationException>();
        calls.Should().NotContain("schema");
    }

    [Fact]
    public async Task A_cancelled_boot_runs_no_schema_work()
    {
        var services = new ServiceCollection();
        AddLambda(services, valid: true);
        await using var provider = services.BuildServiceProvider();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        var act = () => StartupOptionsValidation.ValidateThenAsync(provider, SchemaWork, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().NotContain("schema");
    }

    private static Type AddLambda(IServiceCollection services, bool valid)
    {
        services.AddOptions<LambdaOptions>()
            .Configure(options => options.Port = valid ? 1883 : 0)
            .Validate(options => options.Port > 0)
            .ValidateOnStart();
        return typeof(LambdaOptions);
    }

    private static Type AddAnnotated(IServiceCollection services, bool valid)
    {
        services.AddOptions<AnnotatedOptions>()
            .Configure(options => options.Host = valid ? "broker" : null)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        return typeof(AnnotatedOptions);
    }

    private Type AddCustomValidated(IServiceCollection services, bool valid)
    {
        services.AddSingleton<IValidateOptions<CustomValidatedOptions>>(new RecordingOptionsValidator(calls));
        services.AddOptions<CustomValidatedOptions>()
            .Configure(options => options.Valid = valid)
            .ValidateOnStart();
        return typeof(CustomValidatedOptions);
    }

    private sealed class LambdaOptions
    {
        public int Port { get; set; }
    }

    private sealed class AnnotatedOptions
    {
        [Required]
        public string? Host { get; set; }
    }

    private sealed class CustomValidatedOptions
    {
        public bool Valid { get; set; }
    }

    private sealed class RecordingOptionsValidator(List<string> calls) : IValidateOptions<CustomValidatedOptions>
    {
        public ValidateOptionsResult Validate(string? name, CustomValidatedOptions options)
        {
            calls.Add("validate");
            return options.Valid ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail("invalid");
        }
    }

    private sealed class RecordingAsyncValidator(List<string> calls, bool fail) : IAsyncStartupValidator
    {
        public Task ValidateAsync(CancellationToken cancellationToken = default)
        {
            calls.Add("custom");
            return fail
                ? Task.FromException(new OptionsValidationException("custom", typeof(object), ["invalid"]))
                : Task.CompletedTask;
        }
    }

#pragma warning disable SYSLIB0066
    private sealed class SyncOnlyValidator : IStartupValidator
#pragma warning restore SYSLIB0066
    {
        public void Validate()
        {
        }
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.DependencyInjection;

public static class OptionsBuilderAnnotationsExtensions
{
    public static OptionsBuilder<TOptions> ValidateAnnotations<TOptions, TValidator>(this OptionsBuilder<TOptions> builder, string section)
        where TOptions : class
        where TValidator : class, IValidateOptions<TOptions>, new()
    {
        builder.Services.AddSingleton<IValidateOptions<TOptions>>(new SectionNamedValidator<TOptions>(new TValidator(), section));
        return builder;
    }

    private sealed class SectionNamedValidator<TOptions>(IValidateOptions<TOptions> inner, string section) : IValidateOptions<TOptions>
        where TOptions : class
    {
        public ValidateOptionsResult Validate(string? name, TOptions options)
        {
            var result = inner.Validate(name, options);
            return result.Failed
                ? ValidateOptionsResult.Fail(result.Failures.Select(failure => $"{section}:{failure}"))
                : result;
        }
    }
}

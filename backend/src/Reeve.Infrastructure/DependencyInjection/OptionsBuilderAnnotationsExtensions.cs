using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.DependencyInjection;

public static class OptionsBuilderAnnotationsExtensions
{
    public static OptionsBuilder<TOptions> ValidateAnnotations<TOptions, TValidator>(this OptionsBuilder<TOptions> builder)
        where TOptions : class
        where TValidator : class, IValidateOptions<TOptions>
    {
        builder.Services.AddSingleton<IValidateOptions<TOptions>, TValidator>();
        return builder;
    }
}

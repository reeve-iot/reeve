using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterHelpers(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<HelpersOptions>()
            .Bind(configuration.GetSection(HelpersOptions.SectionName));

        services.AddSingleton(sp =>
        {
            var metrics = new Reeve.Infrastructure.Helpers.HelperMetrics(sp.GetRequiredService<IMeterFactory>());
            metrics.SetDependencyCountProvider(() =>
                sp.GetRequiredService<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Helpers.Reconciling.HelperState>>()
                    .TryGet()?.DependencyRowCount ?? 0);
            return metrics;
        });
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperGraphs>();
        services.AddSingleton<IHelperEvaluationRequests, HelperEvaluationRequests>();

        services.AddSingleton<ReeveWorkflow.Core.Expressions.IExpressionDependencyWalker,
            ReeveWorkflow.Core.Expressions.ExpressionDependencyWalker>();

        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new Reeve.Infrastructure.Helpers.DeviceNameChangeInterceptor(
                () => sp.GetRequiredService<Reeve.Application.Helpers.IHelperDeviceRenameHandler>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Helpers.DeviceNameChangeInterceptor>>()));

        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(
            _ => new Reeve.Infrastructure.Persistence.BuiltInAdministratorGuardInterceptor());

        services.AddHostedService<Reeve.Infrastructure.Helpers.HelperReevaluationDispatcher>();

        services.AddSingleton<Reeve.Application.Helpers.IHelperDeviceRenameHandler,
            Reeve.Infrastructure.Helpers.HelperDeviceRenameHandler>();

        services.AddScoped<Reeve.Application.Helpers.IHelperExpressionSchemaProvider,
            Reeve.Infrastructure.Helpers.HelperExpressionSchemaProvider>();

        services.AddScoped<Reeve.Application.Helpers.IHelperExpressionPreviewService,
            Reeve.Infrastructure.Helpers.HelperExpressionPreviewService>();


        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperTypedTreeCache>();
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperEvaluationContextBuilder>();
        services.AddHelperValueWriter();
        services.AddSingleton<ILiveHelperValues, GrainHelperValues>();
        services.TryAddSingleton<IHelperRealtimeNotifier, NoHelperRealtimeNotifier>();
        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new HelperGrainResetInterceptor(
                () => sp.GetRequiredService<ILiveHelperValues>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HelperGrainResetInterceptor>>()));
        services.AddSingleton<IHelperEvaluator, HelperEvaluator>();
        services.AddBackendSiloService<IHelperEvaluator>();

        services.AddSingleton<HelperService>();
        services.AddSingleton<IHelperService>(sp => sp.GetRequiredService<HelperService>());
        services.AddSingleton<HelperResolver>();
        services.AddSingleton<IHelperResolver>(sp => sp.GetRequiredService<HelperResolver>());
        services.AddSingleton<IHelperIds>(sp => sp.GetRequiredService<HelperResolver>());
        services.AddSingleton<IHelperEvaluationResolvers, HelperEvaluationResolvers>();
    }
}

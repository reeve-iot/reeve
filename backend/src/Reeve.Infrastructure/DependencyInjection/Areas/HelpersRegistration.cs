using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Cluster.Units;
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
                (sp.GetRequiredService<Reeve.Cluster.IClusterGenerations>().Current?
                    .Get(Reeve.Infrastructure.Helpers.Reconciling.HelperReconciler.Type)
                    as Reeve.Infrastructure.Helpers.Reconciling.HelperState)?.DependencyRowCount ?? 0);
            return metrics;
        });
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperGraphs>();
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperGraphView>();
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperEvaluationQueue>(sp =>
        {
            var meterFactory = sp.GetRequiredService<IMeterFactory>();
            var queue = new Reeve.Infrastructure.Helpers.HelperEvaluationQueue(meterFactory);
            var metrics = sp.GetRequiredService<Reeve.Infrastructure.Helpers.HelperMetrics>();
            metrics.SetQueueDepthProvider(() => queue.Count);
            return queue;
        });
        services.AddSingleton<Reeve.Application.Helpers.IHelperEvaluationQueue>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Helpers.HelperEvaluationQueue>());

        services.AddSingleton<ReeveWorkflow.Core.Expressions.IExpressionDependencyWalker,
            ReeveWorkflow.Core.Expressions.ExpressionDependencyWalker>();

        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new Reeve.Infrastructure.Helpers.DeviceNameChangeInterceptor(
                () => sp.GetRequiredService<Reeve.Application.Helpers.IHelperDeviceRenameHandler>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Helpers.DeviceNameChangeInterceptor>>()));

        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(
            _ => new Reeve.Infrastructure.Persistence.BuiltInAdministratorGuardInterceptor());

        services.AddHostedService<Reeve.Infrastructure.Helpers.HelperReevaluationDispatcher>();

        services.AddReeveUnit<Reeve.Infrastructure.Helpers.HelperTimeTickOwnedUnit>(
            Reeve.Infrastructure.Helpers.HelperTimeTickOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddSingleton<Reeve.Application.Helpers.IHelperDeviceRenameHandler,
            Reeve.Infrastructure.Helpers.HelperDeviceRenameHandler>();

        services.AddScoped<Reeve.Application.Helpers.IHelperExpressionSchemaProvider,
            Reeve.Infrastructure.Helpers.HelperExpressionSchemaProvider>();

        services.AddScoped<Reeve.Application.Helpers.IHelperExpressionPreviewService,
            Reeve.Infrastructure.Helpers.HelperExpressionPreviewService>();


        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperTypedTreeCache>();
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperEvaluationWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Helpers.HelperEvaluationWorker>());

        services.AddSingleton<HelperService>();
        services.AddSingleton<IHelperService>(sp => sp.GetRequiredService<HelperService>());
        services.AddSingleton<IHelperResolver, HelperResolver>();
    }
}

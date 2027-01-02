using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal static class GateTestKit
{
    public static DeviceModelGate Gate(ReeveDbContext db, IDeviceModelJobStore jobs, IDeviceModelJobSignal signal)
    {
        var alerts = Substitute.For<IDeviceModelAlerts>();
        return Gate(db, jobs, signal, new DeviceRehomeAnnouncer(alerts), new DeviceExposureAnnouncer(alerts));
    }

    public static DeviceModelGate Gate(ReeveDbContext db, IDeviceModelJobStore jobs, IDeviceModelJobSignal signal,
        Reeve.Infrastructure.BusinessEvents.IBusinessEvents events)
    {
        var alerts = Substitute.For<IDeviceModelAlerts>();
        return new(db, jobs, signal, Drafts(db), new WorkflowInputDeclarations(db.WorkflowStore()), new DeviceRehomeAnnouncer(alerts),
            new DeviceExposureAnnouncer(alerts), TimeProvider.System, NullLogger<DeviceModelGate>.Instance, events);
    }

    public static DeviceModelGate Gate(ReeveDbContext db, IDeviceModelJobStore jobs, IDeviceModelJobSignal signal,
        IDeviceRehomeAnnouncer announcer) =>
        Gate(db, jobs, signal, announcer, Substitute.For<IDeviceExposureAnnouncer>());

    public static DeviceModelGate Gate(ReeveDbContext db, IDeviceModelJobStore jobs, IDeviceModelJobSignal signal,
        IDeviceRehomeAnnouncer announcer, IDeviceExposureAnnouncer exposureAnnouncer,
        TimeProvider? time = null) =>
        new(db, jobs, signal, Drafts(db), new WorkflowInputDeclarations(db.WorkflowStore()), announcer, exposureAnnouncer,
            time ?? TimeProvider.System, NullLogger<DeviceModelGate>.Instance, new ModelChangeRows());

    public static IWorkflowDraftRewriter Drafts(ReeveDbContext db) =>
        new WorkflowDraftRewriter(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, new WorkflowBlockRegistry([], [], true)));

    public static IServiceCollection AddGate(IServiceCollection services)
    {
        Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(services);
        services.AddGateAnnouncementFakes();
        services.TryAddSingleton(NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
        services.TryAddSingleton(HandBuiltApplicationServices.WorkflowOptions);
        services.AddScoped(sp => Drafts(sp.GetRequiredService<ReeveDbContext>()));
        services.AddScoped<IWorkflowInputDeclarations>(sp => new WorkflowInputDeclarations(sp.GetRequiredService<ReeveDbContext>().WorkflowStore()));
        return services;
    }
}

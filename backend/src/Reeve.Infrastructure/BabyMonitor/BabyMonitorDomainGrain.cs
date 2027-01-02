using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.BabyMonitor;

[GrainType("baby-monitor")]
internal sealed class BabyMonitorDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

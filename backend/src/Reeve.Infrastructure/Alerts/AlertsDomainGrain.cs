using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Alerts;

[GrainType("alerts")]
internal sealed class AlertsDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

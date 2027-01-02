using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Automations;

[GrainType("automations")]
internal sealed class AutomationsDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

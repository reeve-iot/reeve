using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Utility;

[GrainType("energy")]
internal sealed class EnergyDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

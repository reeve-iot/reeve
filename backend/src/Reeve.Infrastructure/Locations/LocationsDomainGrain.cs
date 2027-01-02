using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Locations;

[GrainType("locations")]
internal sealed class LocationsDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

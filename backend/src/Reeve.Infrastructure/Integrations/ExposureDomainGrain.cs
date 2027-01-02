using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Integrations;

[GrainType("exposure")]
internal sealed class ExposureDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

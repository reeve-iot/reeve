using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Devices;

[GrainType("devices")]
internal sealed class DevicesDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

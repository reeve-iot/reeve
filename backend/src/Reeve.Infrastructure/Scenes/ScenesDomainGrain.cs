using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Scenes;

[GrainType("scenes")]
internal sealed class ScenesDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

using AwesomeAssertions;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.BabyMonitor;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorHouseholdTests
{
    private readonly Guid camera = Guid.NewGuid();

    [Fact]
    public void A_camera_leads_to_the_profiles_that_listen_to_it_whatever_the_case_of_the_class()
    {
        var crying = Profile(camera, " Crying ");
        var barking = Profile(camera, "barking");
        var household = new BabyMonitorHousehold([crying, barking, Profile(Guid.NewGuid(), "crying")]);

        household.ProfilesFor(camera, "CRYING").Should().Equal(crying.Id);
        household.ProfilesFor(camera, "speech").Should().BeEmpty();
        household.ProfilesListeningTo(camera).Should().BeEquivalentTo([crying.Id, barking.Id]);
    }

    [Fact]
    public void A_profile_without_a_camera_or_a_sound_class_is_found_but_listens_to_nothing()
    {
        var blind = Profile(null, "crying");
        var deaf = Profile(camera);
        var household = new BabyMonitorHousehold([blind, deaf]);

        household.Find(blind.Id).Should().BeSameAs(blind);
        household.Find(deaf.Id).Should().BeSameAs(deaf);
        household.Find(Guid.NewGuid()).Should().BeNull();
        household.ProfilesListeningTo(camera).Should().BeEmpty();
    }

    private static BabyMonitorProfileSnapshot Profile(Guid? camera, params string[] classes)
    {
        var id = Guid.NewGuid();
        return new(id, "Nursery", camera, new Dictionary<Guid, string>(),
            new BabyMonitorRules(id, 1, camera, new HashSet<string>(classes), 2, TimeSpan.FromSeconds(10), .6,
                false, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(3), null));
    }
}

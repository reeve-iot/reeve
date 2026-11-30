using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class TwoFactorChallengeWiringGuardTests
{
    private static readonly string[] Lifetimes = ["AddSingleton", "AddTransient", "AddScoped"];

    [Fact]
    public void Both_singletons_are_constructor_collaborators_of_both_ends_of_their_handover()
    {
        var handovers = new (Type Singleton, Type[] Collaborators)[]
        {
            (typeof(TwoFactorChallengeState), [typeof(LoginViewModel), typeof(TwoFactorChallengeViewModel)]),
            (typeof(ChallengeBinding), [typeof(SessionService), typeof(TwoFactorChallengeViewModel)]),
        };

        foreach (var (singleton, collaborators) in handovers)
        {
            foreach (var consumer in collaborators)
            {
                consumer
                    .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                    .SelectMany(constructor => constructor.GetParameters())
                    .Any(parameter => parameter.ParameterType == singleton)
                    .Should().BeTrue(
                        $"{consumer.Name} must take {singleton.Name} as a constructor parameter — otherwise the "
                        + "registration is inert and the handover silently has one end");
            }
        }
    }
}

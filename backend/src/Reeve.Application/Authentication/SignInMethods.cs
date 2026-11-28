namespace Reeve.Application.Authentication;

public static class SignInMethods
{
    public static bool KeepsAWayIn(SignInMethodSnapshot methods) =>
        methods.HasPassword || methods.Providers.Count > 0;
}

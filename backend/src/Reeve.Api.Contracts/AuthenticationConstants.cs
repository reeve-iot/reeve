namespace Reeve.Contracts;

public static class AuthenticationConstants
{
    public const string SessionIdClaim = "reeve.session_id";
    public const string AccessTokenType = "access";
    public const string BootstrapPasswordChangeTokenType = "bootstrap-password-change";
    public const string TokenTypeClaim = "token_type";
    public const string RolesClaim = "roles";
    public const string PermissionsClaim = "permissions";
}

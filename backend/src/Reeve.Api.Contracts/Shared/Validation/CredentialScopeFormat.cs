namespace Reeve.Contracts.Validation;

public static class CredentialScopeFormat
{
    public const string Pattern =
        "^(?:[Hh][Tt][Tt][Pp][Ss]?://)?"
        + "[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*"
        + "(?::(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5]))?"
        + "/?$";
}

namespace Reeve.Infrastructure.Utility;

internal static class UtilityEnum
{
    public static T Parse<T>(string value, string fieldName) where T : struct, System.Enum
    {
        if (System.Enum.TryParse<T>(value, ignoreCase: false, out var parsed) && System.Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw new System.ArgumentException($"'{value}' is not a valid {fieldName}.");
    }
}

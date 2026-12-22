using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.OrleansStore;

public readonly record struct StoreVersion(string Value)
{
    public const int Revision = 2;

    private const string NamedByPackage = "10.4.2+store.2";

    private const string ContentOfNamedByPackage = "sha256:5c3dba63f99d44595bc26d09147003f9215aeff92054adb813e7e0b09304de1e+2";

    public static StoreVersion Current { get; } = new($"sha256:{HashOfScripts()}+{Revision}");

    public static StoreVersion Stored(string text) => new(text == NamedByPackage ? ContentOfNamedByPackage : text);

    public override string ToString() => Value;

    private static string HashOfScripts() =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(OrleansStoreScripts.InOrder()))));
}

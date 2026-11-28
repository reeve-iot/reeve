namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed record MediaPlaneSource(Uri Address, string? Username = null, string? Password = null)
{
    public bool HeldOpen { get; init; }

    public override string ToString() => $"MediaPlaneSource {{ Address = {Address.Scheme}://{Address.Authority} }}";

    public Uri ToPullAddress()
    {
        if (string.IsNullOrEmpty(Username))
        {
            return Address;
        }

        return new UriBuilder(Address)
        {
            UserName = Uri.EscapeDataString(Username),
            Password = Password is null ? string.Empty : Uri.EscapeDataString(Password),
        }.Uri;
    }
}

using System.Globalization;
using Reeve.Contracts;

namespace Reeve.Mobile.Core.ViewModels;

public sealed record PasskeyListItem(Guid Id, string FriendlyName, string AddedCaption)
{
    public const string AddedCaptionFormat = "Added {0}";

    public string AutomationId => $"SecurityPasskey{Id:N}";

    public static PasskeyListItem From(WebAuthnCredentialResponse credential) =>
        new(
            credential.Id,
            credential.FriendlyName,
            string.Format(
                CultureInfo.CurrentCulture,
                AddedCaptionFormat,
                credential.CreatedAt.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)));
}

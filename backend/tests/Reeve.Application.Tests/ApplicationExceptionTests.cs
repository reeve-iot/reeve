using AwesomeAssertions;
using Reeve.Application.Authentication;
using Reeve.Application.Devices;
using Reeve.Contracts;

namespace Reeve.Application.Tests;

public sealed class ApplicationExceptionTests
{
    [Fact]
    public void Authentication_exceptions_expose_expected_messages()
    {
        var invalidCredentials = new InvalidCredentialsException();
        var invalidBootstrapToken = new InvalidBootstrapPasswordChangeTokenException();
        var bootstrapNotRequired = new BootstrapPasswordChangeNotRequiredException();
        var invalidRefreshToken = new InvalidRefreshTokenException();
        var oidcProviderNotFound = new OidcProviderNotFoundException();
        var invalidOidcState = new InvalidOidcStateException();
        var invalidOidcCallback = new InvalidOidcCallbackException("OIDC callback failed: code missing.");
        var localLoginDisabled = new LocalLoginDisabledException();

        invalidCredentials.Message.Should().Be("The supplied credentials are invalid.");
        invalidBootstrapToken.Message.Should().Be("The bootstrap password change token is invalid or expired.");
        bootstrapNotRequired.Message.Should().Be("The account does not require a bootstrap password change.");
        invalidRefreshToken.Message.Should().Be("The refresh token is invalid or expired.");
        oidcProviderNotFound.Message.Should().Be("The requested OIDC provider was not found or is disabled.");
        invalidOidcState.Message.Should().Be("The OIDC state parameter is invalid or expired.");
        invalidOidcCallback.Message.Should().Be("OIDC callback failed: code missing.");
        localLoginDisabled.Message.Should().Be("Standard login is disabled. Please use OIDC sign-in.");
    }

    [Fact]
    public void StoredSession_local_login_session_has_null_oidc_metadata()
    {
        var userId = Guid.NewGuid();
        var user = new CurrentUserResponse(userId, "jane", "Jane Doe", null, false, [], []);

        var session = new StoredSession(userId, user, DateTimeOffset.UtcNow);

        session.OidcProviderId.Should().BeNull();
        session.IdpRefreshToken.Should().BeNull();
        session.IdpAccessTokenExpiresAt.Should().BeNull();
    }

    [Fact]
    public void StoredSession_oidc_session_carries_provider_id_and_refresh_token_for_renewal()
    {
        var userId = Guid.NewGuid();
        var oidcProviderId = Guid.NewGuid();
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        var user = new CurrentUserResponse(userId, "john", "John Doe", "john@example.com", false, ["member"], ["devices.view"]);

        var session = new StoredSession(userId, user, DateTimeOffset.UtcNow, oidcProviderId, "idp-refresh-token", expiresAt);

        session.OidcProviderId.Should().Be(oidcProviderId);
        session.IdpRefreshToken.Should().Be("idp-refresh-token");
        session.IdpAccessTokenExpiresAt.Should().Be(expiresAt);
    }

    [Fact]
    public void UnmappedProperty_can_be_constructed_with_expected_properties()
    {
        var prop = new UnmappedProperty("temperature", "Temperature", UnmappedPropertyValueType.Number,
            "21.5", null, false, "°C", "Current temperature");

        prop.Key.Should().Be("temperature");
        prop.DisplayName.Should().Be("Temperature");
        prop.ValueType.Should().Be(UnmappedPropertyValueType.Number);
        prop.CurrentValue.Should().Be("21.5");
        prop.Unit.Should().Be("°C");
        prop.Description.Should().Be("Current temperature");
        prop.Writable.Should().BeFalse();
    }

    [Fact]
    public void UnmappedProperty_with_enum_type_stores_allowed_values()
    {
        var allowed = new[] { "on", "off", "auto" };
        var prop = new UnmappedProperty("mode", "Mode", UnmappedPropertyValueType.Enum, "on", allowed, true);

        prop.AllowedValues.Should().BeEquivalentTo(allowed);
        prop.Writable.Should().BeTrue();
    }
}

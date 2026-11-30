using System.Net;
using System.Text;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class TwoFactorApiClientTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return responder(request);
        }
    }

    private const string BaseUrl = "https://home.example.local";

    private static HttpResponseMessage Json(string payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private static (TwoFactorApiClient Client, StubHttpMessageHandler Handler, FakeSessionManager Session)
        BuildSut(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHttpMessageHandler(responder);
        var session = new FakeSessionManager { BaseUrl = BaseUrl };
        return (new TwoFactorApiClient(new HttpClient(handler), session), handler, session);
    }

    [Fact]
    public async Task GetStatusAsync_reads_the_status_endpoint_and_projects_every_field()
    {
        var (client, handler, _) = BuildSut(_ => Json(
            """
            {"enrolled":true,"confirmed":true,"confirmedAt":"2026-08-01T10:00:00+00:00",
             "lastUsedAt":"2026-08-05T09:30:00+00:00","remainingBackupCodes":7}
            """));

        var status = await client.GetStatusAsync();

        handler.Requests.Should().ContainSingle().Which.Should().Match<(HttpMethod Method, string Path, string Body)>(
            r => r.Method == HttpMethod.Get && r.Path == "/api/users/me/2fa/status");
        status.Enrolled.Should().BeTrue();
        status.Confirmed.Should().BeTrue();
        status.RemainingBackupCodes.Should().Be(
            7, "the screen tells the user how many one-shot codes are left, so the number must survive the wire");
        status.ConfirmedAt.Should().Be(
            DateTimeOffset.Parse("2026-08-01T10:00:00+00:00"),
            "the screen dates the enrollment; a dropped timestamp reads as 'confirmed, date unknown'");
        status.LastUsedAt.Should().Be(
            DateTimeOffset.Parse("2026-08-05T09:30:00+00:00"),
            "'last used' is how a user recognises a factor they still hold; a dropped timestamp reads as 'never used'");
    }

    [Fact]
    public async Task BeginEnrollmentAsync_posts_to_enroll_and_returns_the_secret_uri_and_codes()
    {
        var (client, handler, _) = BuildSut(_ => Json(
            """
            {"secret":"JBSWY3DPEHPK3PXP",
             "qrCodeUrl":"otpauth://totp/Reeve:alex%40example.com?secret=JBSWY3DPEHPK3PXP&issuer=Reeve",
             "backupCodes":["AAAAA-BBBBB","CCCCC-DDDDD"]}
            """));

        var enrollment = await client.BeginEnrollmentAsync(new TotpEnrollRequest { StepUpToken = "step-up-token" });

        handler.Requests.Should().ContainSingle().Which.Should().Match<(HttpMethod Method, string Path, string Body)>(
            r => r.Method == HttpMethod.Post && r.Path == "/api/users/me/2fa/enroll");
        enrollment.Secret.Should().Be("JBSWY3DPEHPK3PXP");
        enrollment.QrCodeUrl.Should().StartWith(
            "otpauth://", "the backend already builds the otpauth URI; the app must not re-derive it");
        enrollment.BackupCodes.Should().HaveCount(2);
        enrollment.BackupCodes.Should().Equal(
            ["AAAAA-BBBBB", "CCCCC-DDDDD"],
            "the plaintext codes exist nowhere else after this response; their VALUES must survive the wire, in order");
    }

    [Fact]
    public async Task ConfirmEnrollmentAsync_posts_the_code_to_verify_enrollment_and_tolerates_the_empty_204()
    {
        var (client, handler, _) = BuildSut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.ConfirmEnrollmentAsync(new TotpVerifyEnrollmentRequest("123456"));

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Path.Should().Be("/api/users/me/2fa/verify-enrollment");
        request.Body.Should().Contain(
            "\"totp\":\"123456\"",
            "the controller binds TotpVerifyEnrollmentRequest, whose Web-cased property name is totp");
    }

    [Fact]
    public async Task DisableAsync_sends_the_password_in_the_body_of_a_DELETE()
    {
        var (client, handler, _) = BuildSut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.DisableAsync(new TotpDisableRequest("Sup3rSecret!"));

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Delete);
        request.Path.Should().Be("/api/users/me/2fa");
        request.Body.Should().Contain(
            "\"currentPassword\":\"Sup3rSecret!\"",
            "the endpoint re-verifies the password from a DELETE BODY (the web client does the same); sending it "
            + "as a query parameter would put a password in every access log between here and the server");
    }

    [Fact]
    public async Task A_401_on_the_status_read_tears_the_dead_session_down()
    {
        var (client, _, session) = BuildSut(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"detail":"Unauthenticated","status":401}""", Encoding.UTF8, "application/problem+json"),
        });

        var act = async () => await client.GetStatusAsync();

        await act.Should().ThrowAsync<ApiException>();
        session.UnauthorizedNotifications.Should().Be(
            1,
            "nothing on the status read carries a password, so its 401 can only mean the rv_session cookie is dead "
            + "— the shell must be told, or the user sits on a screen that will never load");
    }

    [Fact]
    public async Task A_401_on_starting_setup_tears_the_dead_session_down()
    {
        var (client, handler, session) = BuildSut(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"detail":"Unauthenticated","status":401}""", Encoding.UTF8, "application/problem+json"),
        });

        var act = async () => await client.BeginEnrollmentAsync(new TotpEnrollRequest { StepUpToken = "step-up-token" });

        var thrown = (await act.Should().ThrowAsync<ApiException>()).Which;
        thrown.StatusCode.Should().Be(
            401, "and the throw still reaches the view-model, which owns the sentence the user reads");
        handler.Requests.Should().ContainSingle().Which.Path.Should().Be(
            "/api/users/me/2fa/enroll", "arrangement: the 401 has to be the ENROLL call's, not another route's");
        session.UnauthorizedNotifications.Should().Be(
            1,
            "nothing on POST /enroll carries a password, so its 401 can only mean the rv_session cookie is dead — and "
            + "unreported it leaves the user retrying \"Setup could not be started\" forever with no route to login");
        session.IsAuthenticated.Should().BeFalse("the shell is on its way to the sign-in screen");
    }

    [Fact]
    public async Task A_401_on_confirming_the_enrollment_tears_the_dead_session_down()
    {
        var (client, handler, session) = BuildSut(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"detail":"Unauthenticated","status":401}""", Encoding.UTF8, "application/problem+json"),
        });

        var act = async () => await client.ConfirmEnrollmentAsync(new TotpVerifyEnrollmentRequest("123456"));

        var thrown = (await act.Should().ThrowAsync<ApiException>()).Which;
        thrown.StatusCode.Should().Be(401);
        handler.Requests.Should().ContainSingle().Which.Path.Should().Be(
            "/api/users/me/2fa/verify-enrollment",
            "arrangement: this is the void-returning overload's only caller, so the route is what identifies it");
        session.UnauthorizedNotifications.Should().Be(
            1,
            "verify-enrollment carries a six-digit code and no password, so its 401 is a dead session and nothing "
            + "else. Unreported, the user is left tapping the one irreversible button on the screen against a session "
            + "that will never accept it");
        session.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task A_401_from_a_wrong_disable_password_leaves_the_session_alone()
    {
        var (client, _, session) = BuildSut(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"detail":"Invalid password","status":401}""", Encoding.UTF8, "application/problem+json"),
        });

        var act = async () => await client.DisableAsync(new TotpDisableRequest("wrong-password"));

        var thrown = (await act.Should().ThrowAsync<ApiException>()).Which;
        thrown.StatusCode.Should().Be(401);
        session.UnauthorizedNotifications.Should().Be(
            0,
            "DELETE /api/users/me/2fa re-verifies the password and answers a wrong one with 401. Treating that as a "
            + "dead session would sign the user out for a typo — destroying their session as the punishment for "
            + "mistyping their own password, on the one screen where they are proving they are still present");
        session.IsAuthenticated.Should().BeTrue("the session was never invalidated, only the password rejected");
        thrown.Message.Should().Be(
            "Invalid password",
            "the screen has to tell the user WHICH thing was wrong; a 401 whose detail was discarded reads as "
            + "'your session died' on the one route where that is the wrong answer");
    }
}

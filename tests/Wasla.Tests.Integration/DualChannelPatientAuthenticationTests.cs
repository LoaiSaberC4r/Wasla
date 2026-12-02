using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BuildingBlock.Application.Abstraction.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Features.Notifications;
using Wasla.Application.Security;
using Wasla.Domain.Security;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;
using static Wasla.Tests.Integration.Phase13ApiFixture;

namespace Wasla.Tests.Integration;

public sealed class DualChannelPatientAuthenticationTests
{
    private const string Mobile = "01012345678";
    private const string OtherMobile = "01112345678";
    private const string Password = "SyntheticPass123!";
    private const string ReplacementPassword = "SyntheticNewPass456!";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mobile_only_registration_and_reset_preserve_the_patient_link_and_access_token_claims(bool sqlServer)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer, mobileAuthentication: true);
        using var client = app.CreateClient();
        var created = await RegisterMobileAsync(app, client);
        var patient = created.GetProperty("patientId").GetGuid();
        var account = created.GetProperty("applicationUserId").GetGuid();
        foreach (var identifier in new[] { "01012345678", "+201012345678", "00201012345678" })
        {
            var token = await LoginAsync(client, identifier, Password, "Mobile");
            var parsed = new JwtSecurityTokenHandler().ReadJwtToken(token);
            Assert.DoesNotContain(parsed.Claims, c => c.Type == JwtClaimTypesCustom.Email);
            Assert.Equal(patient.ToString(), parsed.Claims.Single(c => c.Type == "patientId").Value);
        }

        await app.WithDbAsync(async db =>
        {
            var user = await db.ApplicationUsers.SingleAsync(u => u.Id == account, Ct);
            Assert.Null(user.Email);
            Assert.Equal(Mobile, user.VerifiedMobileNumber);
            Assert.True(user.UpdateContactPhone(OtherMobile).IsSuccess);
            await db.SaveChangesAsync(Ct);
        });
        using (var invalid = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier = OtherMobile, identifierType = "Mobile", password = Password }, Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);

        const string resetPath = "/api/v1/auth/forgot-password/request-otp";
        var first = await StartAsync(client, resetPath, new { channel = "WhatsApp", destination = Mobile });
        var oldOtp = Code(await AuthenticationDeliveryTestMailbox.TextAsync(app.Services, first, Ct));
        app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(61);
        var reset = await StartAsync(client, resetPath, new { channel = "WhatsApp", destination = "+20 10 1234 5678" });
        using (var stale = await client.PostAsJsonAsync("/api/v1/auth/forgot-password/verify-otp", new { requestId = first, otp = oldOtp }, Ct))
            Assert.False(stale.IsSuccessStatusCode);
        var text = await AuthenticationDeliveryTestMailbox.TextAsync(app.Services, reset, Ct);
        var otp = Code(text);
        using (var wrong = await client.PostAsJsonAsync("/api/v1/auth/forgot-password/verify-otp", new { requestId = reset, otp = Wrong(otp) }, Ct))
            Assert.False(wrong.IsSuccessStatusCode);
        await app.WithDbAsync(async db => Assert.Equal(1, (await db.PasswordResetChallenges.SingleAsync(c => c.Id == reset, Ct)).FailedAttemptCount));
        using var verified = await client.PostAsJsonAsync("/api/v1/auth/forgot-password/verify-otp", new { requestId = reset, otp }, Ct);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        var resetToken = (await JsonAsync(verified)).GetProperty("resetToken").GetString();
        using var finished = await client.PostAsJsonAsync("/api/v1/auth/forgot-password/reset",
            new { requestId = reset, resetToken, newPassword = ReplacementPassword, confirmPassword = ReplacementPassword }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, finished.StatusCode);
        var newToken = await LoginAsync(client, Mobile, ReplacementPassword, "Mobile");
        client.DefaultRequestHeaders.Authorization = new("Bearer", newToken);
        using var meResponse = await client.GetAsync("/api/v1/auth/me", Ct);
        var me = await JsonAsync(meResponse);
        Assert.Equal(account, me.GetProperty("applicationUserId").GetGuid());
        Assert.Equal(patient, me.GetProperty("patientId").GetGuid());
        Assert.Equal(JsonValueKind.Null, me.GetProperty("email").ValueKind);
        Assert.False(me.GetProperty("patientIdentityEmailVerified").GetBoolean());
        Assert.True(me.GetProperty("patientIdentityMobileVerified").GetBoolean());
        Assert.Equal(OtherMobile, me.GetProperty("phoneNumber").GetString());
    }

    [Fact]
    public async Task Credential_change_requires_both_scoped_proofs_and_keeps_contact_email_separate()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(mobileAuthentication: true);
        using var client = app.CreateClient();
        var patient = (await RegisterMobileAsync(app, client)).GetProperty("patientId").GetGuid();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await LoginAsync(client, Mobile, Password, "Mobile"));
        const string path = "/api/v1/patients/me/authentication-methods/change/";
        const string email = "enrolled@example.test";
        using var started = await client.PostAsJsonAsync(path + "start", new { currentPassword = Password, channel = "Email", destination = email }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var id = (await JsonAsync(started)).GetProperty("operationId").GetGuid();

        using var early = await PostWithKeyAsync(client, path + "complete", new { operationId = id });
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        var initial = await DeliveryCodeAsync(app, Mobile, AuthenticationDeliveryPurpose.ConfirmCredential);
        using var existing = await client.PostAsJsonAsync(path + "verify-existing", new { operationId = id, otp = initial }, Ct);
        Assert.Equal(HttpStatusCode.OK, existing.StatusCode);
        using var next = await client.PostAsJsonAsync(path + "start-new", new { operationId = id }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, next.StatusCode);
        var newCode = await DeliveryCodeAsync(app, email, AuthenticationDeliveryPurpose.VerifyNewCredential);
        using var wrong = await client.PostAsJsonAsync(path + "verify-new", new { operationId = id, otp = Wrong(newCode) }, Ct);
        Assert.False(wrong.IsSuccessStatusCode);
        using var confirmed = await client.PostAsJsonAsync(path + "verify-new", new { operationId = id, otp = newCode }, Ct);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var key = Guid.NewGuid().ToString();
        using var complete = await PostWithKeyAsync(client, path + "complete", new { operationId = id }, key);
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        using var replay = await PostWithKeyAsync(client, path + "complete", new { operationId = id }, key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        _ = await LoginAsync(client, email, Password, "Email");
        await app.WithDbAsync(async db => Assert.Null((await db.Patients.SingleAsync(p => p.Id == patient, Ct)).Email));
    }

    [Fact]
    public async Task Reviewed_account_recovery_requires_independent_completion_proof_and_preserves_identity()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(mobileAuthentication: true);
        using var client = app.CreateClient();
        using var admin = await app.ClientAsync("root");
        using var staff = await app.ClientAsync("reception");
        var created = await RegisterMobileAsync(app, client);
        var patient = created.GetProperty("patientId").GetGuid();
        var account = created.GetProperty("applicationUserId").GetGuid();
        var intake = await StartAsync(client, "/api/v1/account-recovery/start", new { destination = OtherMobile });
        var verificationToken = await VerifyAsync(app, client, "/api/v1/account-recovery/verify-destination", intake);
        var fields = new Dictionary<string, string> { ["identifier"] = "mobile-auth-user", ["identifierType"] = "Username",
            ["applicantName"] = "هوية تجريبية mobile-auth", ["dateOfBirth"] = "1990-02-03", ["gender"] = "Male" };
        using var submitted = await Phase5IdentityApi.FormAsync(client, "/api/v1/account-recovery/requests", fields, evidence: true, onboarding: verificationToken);
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        var response = await JsonAsync(submitted);
        var id = response.GetProperty("requestId").GetGuid();
        var tracking = response.GetProperty("trackingToken").GetString()!;
        var appPath = $"/api/v1/account-recovery/requests/{id}";
        var adminPath = $"/api/v1/admin/account-recovery/{id}";
        using (var anonymous = await client.GetAsync(appPath, Ct)) Assert.Equal(HttpStatusCode.NotFound, anonymous.StatusCode);
        using (var denied = await staff.GetAsync(adminPath, Ct)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var detailResponse = await admin.GetAsync(adminPath, Ct);
        var detail = await JsonAsync(detailResponse);
        Assert.Equal(patient, detail.GetProperty("patientId").GetGuid());
        Assert.Equal(account, detail.GetProperty("accountId").GetGuid());
        var version = detail.GetProperty("request").GetProperty("rowVersion").GetString();
        var evidence = detail.GetProperty("evidence")[0].GetProperty("id").GetGuid();
        using var approved = await admin.PostAsJsonAsync(adminPath + "/approve", new { rowVersion = version, targetPatientId = patient,
            reason = "Synthetic official identity and existing patient linkage reviewed", reviewedEvidenceIds = new[] { evidence } }, Ct);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);

        client.DefaultRequestHeaders.Add("X-Recovery-Token", tracking);
        using var early = await PostWithKeyAsync(client, appPath + "/complete", new { verificationToken, password = ReplacementPassword, confirmPassword = ReplacementPassword });
        Assert.False(early.IsSuccessStatusCode);
        _ = await LoginAsync(client, Mobile, Password, "Mobile");
        var freshId = await StartAsync(client, appPath + "/completion/start", new { });
        verificationToken = await VerifyAsync(app, client, appPath + "/completion/verify", freshId);
        using var completed = await PostWithKeyAsync(client, appPath + "/complete", new { verificationToken,
            password = ReplacementPassword, confirmPassword = ReplacementPassword });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var token = await LoginAsync(client, OtherMobile, ReplacementPassword, "Mobile");
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var meResponse = await client.GetAsync("/api/v1/auth/me", Ct);
        var me = await JsonAsync(meResponse);
        Assert.Equal(account, me.GetProperty("applicationUserId").GetGuid());
        Assert.Equal(patient, me.GetProperty("patientId").GetGuid());
        Assert.Equal(Mobile, me.GetProperty("phoneNumber").GetString());
    }

    [Fact]
    public async Task Mobile_full_registration_activates_only_after_invitation_bound_otp_and_replay_is_idempotent()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(mobileAuthentication: true);
        using var staff = await app.ClientAsync("reception");
        using var client = app.CreateClient();
        var fields = Phase5IdentityApi.Profile(app, "full-mobile@example.test", true);
        fields.Remove("email");
        fields["phoneNumber"] = Mobile;
        fields["activationChannel"] = "WhatsApp";
        using var started = await Phase5IdentityApi.FormAsync(staff, "/api/v1/patients/full", fields);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var pending = await JsonAsync(started);
        Assert.Equal("PendingActivation", pending.GetProperty("accountStatus").GetString());
        var account = pending.GetProperty("applicationUserId").GetGuid();
        var patient = pending.GetProperty("patientId").GetGuid();
        var invitation = await ReadMobileInvitationAsync(app, Mobile);
        await app.WithDbAsync(async db =>
        {
            var user = await db.ApplicationUsers.SingleAsync(u => u.Id == account, Ct);
            Assert.False(user.IsActive);
            Assert.Null(user.VerifiedMobileNumber);
        });
        using var early = await client.PostAsJsonAsync("/api/v1/patient-onboarding/activate",
            new { invitationToken = invitation, password = Password, confirmPassword = Password }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        var otpId = await StartAsync(client, "/api/v1/patient-onboarding/activation/start", new { invitationToken = invitation });
        var verificationToken = await VerifyAsync(app, client, "/api/v1/patient-onboarding/verify", otpId);
        var key = Guid.NewGuid().ToString();
        var activation = new { invitationToken = invitation, verificationToken, password = Password, confirmPassword = Password };
        using var activated = await PostWithKeyAsync(client, "/api/v1/patient-onboarding/activate", activation, key);
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        Assert.Equal(patient, (await JsonAsync(activated)).GetProperty("patientId").GetGuid());
        using var replay = await PostWithKeyAsync(client, "/api/v1/patient-onboarding/activate", activation, key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        _ = await LoginAsync(client, Mobile, Password, "Mobile");
    }

    [Fact]
    public async Task Reviewed_mobile_claim_preserves_historical_patient_email_and_links_only_after_activation()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(mobileAuthentication: true);
        using var staff = await app.ClientAsync("reception");
        using var admin = await app.ClientAsync("root");
        using var client = app.CreateClient();
        const string historical = "historical-contact@example.test";
        var fields = Phase5IdentityApi.Profile(app, historical);
        fields["phoneNumber"] = OtherMobile;
        using var basic = await Phase5IdentityApi.FormAsync(staff, "/api/v1/patients", fields);
        Assert.Equal(HttpStatusCode.Created, basic.StatusCode);
        var patient = (await JsonAsync(basic)).GetProperty("patientId").GetGuid();
        var otpId = await StartAsync(client, "/api/v1/patient-onboarding/start", new { channel = "WhatsApp", destination = Mobile,
            purpose = "Claim", patientReference = patient });
        fields["patientReference"] = patient.ToString();
        fields["verificationToken"] = await VerifyAsync(app, client, "/api/v1/patient-onboarding/verify", otpId);
        using var submitted = await Phase5IdentityApi.FormAsync(client, "/api/v1/patient-onboarding/claims", fields, evidence: true);
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        var id = (await JsonAsync(submitted)).GetProperty("claimRequestId").GetGuid();
        app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(31);
        var trackingId = await StartAsync(client, "/api/v1/patient-onboarding/start", new { channel = "WhatsApp", destination = Mobile,
            purpose = "ClaimAccess", claimRequestId = id });
        var trackingProof = await VerifyAsync(app, client, "/api/v1/patient-onboarding/verify", trackingId);
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/patient-onboarding/claims/{id}"))
        {
            request.Headers.Add("X-Onboarding-Token", trackingProof);
            using var tracking = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, tracking.StatusCode);
        }
        var path = $"/api/v1/admin/patient-claims/{id}";
        using var details = await admin.GetAsync(path, Ct);
        var claim = await JsonAsync(details);
        Assert.Equal(JsonValueKind.Null, claim.GetProperty("claimant").GetProperty("email").ValueKind);
        var reviewed = claim.GetProperty("evidence")[0].GetProperty("evidenceId").GetGuid();
        using var approval = await PostWithKeyAsync(admin, path + "/approve", new { targetPatientId = patient,
            rowVersion = claim.GetProperty("rowVersion").GetString(), reviewedEvidenceIds = new[] { reviewed }, reviewNote = "Synthetic historical contact reviewed" });
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        await app.WithDbAsync(async db => Assert.False(await db.PatientAccountLinks.AnyAsync(l => l.PatientId == patient, Ct)));
        var invitation = await ReadMobileInvitationAsync(app, Mobile);
        var activateId = await StartAsync(client, "/api/v1/patient-onboarding/activation/start", new { invitationToken = invitation });
        var verificationToken = await VerifyAsync(app, client, "/api/v1/patient-onboarding/verify", activateId);
        using var activated = await client.PostAsJsonAsync("/api/v1/patient-onboarding/activate", new { invitationToken = invitation,
            verificationToken, password = Password, confirmPassword = Password }, Ct);
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        var account = (await JsonAsync(activated)).GetProperty("applicationUserId").GetGuid();
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(historical, (await db.Patients.SingleAsync(p => p.Id == patient, Ct)).Email);
            Assert.Null((await db.ApplicationUsers.SingleAsync(u => u.Id == account, Ct)).Email);
            Assert.Equal(account, (await db.PatientAccountLinks.SingleAsync(l => l.PatientId == patient, Ct)).ApplicationUserId);
        });
    }

    [Fact]
    public async Task Legacy_email_login_survives_while_reset_waits_for_legacy_verification()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(mobileAuthentication: true);
        using var client = app.CreateClient();
        await app.WithDbAsync(async db =>
        {
            var legacy = await db.ApplicationUsers.SingleAsync(u => u.UserName == "patient", Ct);
            db.Entry(legacy).Property(nameof(ApplicationUser.LegacyPatientEmailLogin)).CurrentValue = true;
            await db.SaveChangesAsync(Ct);
        });
        using var signedIn = await app.ClientAsync("patient");
        var password = Phase13ApiFixture.Password;
        _ = await LoginAsync(client, "patient@example.test", password, "Email");
        var resetId = await StartAsync(client, "/api/v1/auth/forgot-password/request-otp", new { channel = "Email", destination = "patient@example.test" });
        await app.WithDbAsync(async db => Assert.False(await db.PasswordResetChallenges.AnyAsync(c => c.Id == resetId, Ct)));

        const string path = "/api/v1/patients/me/authentication-methods/change/";
        using var started = await signedIn.PostAsJsonAsync(path + "start", new { currentPassword = password, channel = "Email",
            destination = "patient@example.test" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var operationId = (await JsonAsync(started)).GetProperty("operationId").GetGuid();
        var otp = await DeliveryCodeAsync(app, "patient@example.test", AuthenticationDeliveryPurpose.ConfirmCredential);
        using var verified = await signedIn.PostAsJsonAsync(path + "verify-existing", new { operationId, otp }, Ct);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        using var completed = await PostWithKeyAsync(signedIn, path + "complete", new { operationId });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var available = await StartAsync(client, "/api/v1/auth/forgot-password/request-otp", new { channel = "Email", destination = "patient@example.test" });
        var wrong = Wrong(Code(await AuthenticationDeliveryTestMailbox.TextAsync(app.Services, available, Ct)));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var validChallenge = await client.PostAsJsonAsync("/api/v1/auth/forgot-password/verify-otp", new { requestId = available, otp = wrong }, Ct);
            using var neutralReceipt = await client.PostAsJsonAsync("/api/v1/auth/forgot-password/verify-otp", new { requestId = resetId, otp = wrong }, Ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, validChallenge.StatusCode);
            Assert.Equal(validChallenge.StatusCode, neutralReceipt.StatusCode);
            var eligibleError = (await JsonAsync(validChallenge)).GetProperty("errors")[0].GetProperty("code").GetString();
            var neutralError = (await JsonAsync(neutralReceipt)).GetProperty("errors")[0].GetProperty("code").GetString();
            Assert.Equal("Auth.PasswordReset.InvalidOtp", eligibleError);
            Assert.Equal(eligibleError, neutralError);
        }
        await app.WithDbAsync(async db => Assert.NotNull((await db.PasswordResetChallenges.SingleAsync(c => c.Id == available, Ct)).InvalidatedOnUtc));
    }

    [Fact]
    public async Task Destination_cooldown_and_hourly_quota_use_canonical_mobile_across_purposes()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(mobileAuthentication: true);
        using var client = app.CreateClient();
        const string path = "/api/v1/patient-onboarding/start";
        var first = await StartAsync(client, path, new { channel = "WhatsApp", destination = Mobile, purpose = "Register" });
        var limited = await StartAsync(client, path, new { channel = "WhatsApp", destination = "+201012345678", purpose = "Register" });
        await app.WithDbAsync(async db => Assert.False(await db.AuthenticationDeliveries.AnyAsync(c => c.SourceId == limited, Ct)));
        _ = await VerifyAsync(app, client, "/api/v1/patient-onboarding/verify", first);
        foreach (var purpose in new[] { "Claim", "Register", "Claim", "Register" })
        {
            app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(61);
            _ = await StartAsync(client, path, new { channel = "WhatsApp", destination = "00201012345678", purpose });
        }
        var capped = await StartAsync(client, "/api/v1/account-recovery/start", new { destination = Mobile });
        await app.WithDbAsync(async db =>
        {
            Assert.False(await db.AuthenticationDeliveries.AnyAsync(c => c.SourceId == capped, Ct));
            Assert.Equal(5, await db.AuthenticationDeliveries.CountAsync(c => c.Destination == Mobile, Ct));
        });
    }

    [Fact]
    public async Task Authentication_delivery_defers_without_a_post_and_never_replays_an_unknown_submission()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(mobileAuthentication: true);
        var transport = new FakeWhatsAppTransport();
        await using var host = app.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WhatsApp:Enabled"] = "false", ["WhatsApp:Provider"] = "WAHA", ["WhatsApp:BaseUrl"] = "https://waha.example.test",
                ["WhatsApp:ApiKey"] = "isolated-test-transport", ["WhatsApp:Session"] = "test"
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IWhatsAppReadinessProbe>();
                services.RemoveAll<IWhatsAppSender>();
                services.AddSingleton<IWhatsAppReadinessProbe>(transport);
                services.AddSingleton<IWhatsAppSender>(transport);
            });
        });
        using var client = host.CreateClient();
        var first = await StartAsync(client, "/api/v1/patient-onboarding/start", new { channel = "WhatsApp", destination = Mobile, purpose = "Register" });
        await ProcessAsync();
        Assert.Empty(transport.Submissions);
        await app.WithDbAsync(async db =>
        {
            var row = await db.AuthenticationDeliveries.SingleAsync(x => x.SourceId == first, Ct);
            Assert.Equal(AuthenticationDeliveryStatus.Pending, row.Status);
            Assert.Equal(1, row.ReadinessDeferrals);
            Assert.Equal(0, row.Attempts);
            Assert.Null(row.SubmissionStartedOnUtc);
        });
        transport.State = WhatsAppReadinessState.Working;
        app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(31);
        await ProcessAsync();
        var sent = Assert.Single(transport.Submissions);
        Assert.Equal("+201012345678", sent.PhoneNumber);
        Assert.Equal(6, Code(sent.Text).Length);
        app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(1);
        await ProcessAsync();
        Assert.Single(transport.Submissions);
        await app.WithDbAsync(async db =>
        {
            var row = await db.AuthenticationDeliveries.SingleAsync(x => x.SourceId == first, Ct);
            Assert.Equal(AuthenticationDeliveryStatus.Unknown, row.Status);
            Assert.Null(row.ProtectedPayload);
        });
        var retry = await StartAsync(client, "/api/v1/patient-onboarding/start", new { channel = "WhatsApp", destination = "00201012345678", purpose = "Register" });
        Assert.NotEqual(first, retry);
        using var stale = await client.PostAsJsonAsync("/api/v1/patient-onboarding/verify", new { requestId = first, otp = Code(sent.Text) }, Ct);
        Assert.False(stale.IsSuccessStatusCode);

        async Task ProcessAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AuthenticationDeliveryProcessor>().ProcessBatchAsync(Ct);
        }
    }

    private sealed class FakeWhatsAppTransport : IWhatsAppReadinessProbe, IWhatsAppSender
    {
        public WhatsAppReadinessState State { get; set; } = WhatsAppReadinessState.Starting;
        public List<WhatsAppMessage> Submissions { get; } = [];
        public Task<WhatsAppReadiness> CheckAsync(WhatsAppOptions options, CancellationToken cancellationToken) => Task.FromResult(new WhatsAppReadiness(State));
        public Task<WhatsAppSubmission> SendAsync(WhatsAppMessage message, WhatsAppOptions options, CancellationToken cancellationToken)
        {
            Submissions.Add(message);
            return Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.Unknown));
        }
    }

    private static async Task<string> ReadMobileInvitationAsync(Phase13ApiFixture app, string destination)
    {
        string text = "";
        await app.WithDbAsync(async db => text = AuthenticationDeliveryTestMailbox.Text(app.Services,
            await db.AuthenticationDeliveries.SingleAsync(m => m.Destination == destination && m.Purpose == AuthenticationDeliveryPurpose.ActivationInvitation, Ct)));
        return Regex.Match(text, @"invitation: ([A-Za-z0-9_-]+)\.", RegexOptions.CultureInvariant).Groups[1].Value;
    }

    private static async Task<JsonElement> RegisterMobileAsync(Phase13ApiFixture app, HttpClient client)
    {
        var id = await StartAsync(client, "/api/v1/patient-onboarding/start", new { channel = "WhatsApp", destination = Mobile, purpose = "Register" });
        var otp = Code(await AuthenticationDeliveryTestMailbox.TextAsync(app.Services, id, Ct));
        using var legacy = await client.PostAsJsonAsync("/api/v1/patient-onboarding/verify-email", new { requestId = id, otp }, Ct);
        Assert.False(legacy.IsSuccessStatusCode);
        var proof = await VerifyAsync(app, client, "/api/v1/patient-onboarding/verify", id);
        var fields = Phase5IdentityApi.Profile(app, "mobile-auth@example.test");
        fields.Remove("email");
        fields["userName"] = "mobile-auth-user";
        fields["password"] = fields["confirmPassword"] = Password;
        fields["phoneNumber"] = "00201012345678";
        fields["registrationChannel"] = "WhatsApp";
        fields["verificationToken"] = proof;
        using var result = await Phase5IdentityApi.FormAsync(client, "/api/v1/patient-onboarding/register", fields);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        return await JsonAsync(result);
    }

    private static async Task<string> VerifyAsync(Phase13ApiFixture app, HttpClient client, string path, Guid id)
    {
        var otp = Code(await AuthenticationDeliveryTestMailbox.TextAsync(app.Services, id, Ct));
        using var result = await client.PostAsJsonAsync(path, new { requestId = id, otp }, Ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        return (await JsonAsync(result)).GetProperty("verificationToken").GetString()!;
    }

    private static async Task<Guid> StartAsync(HttpClient client, string path, object body)
    {
        using var result = await client.PostAsJsonAsync(path, body, Ct);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        return (await JsonAsync(result)).GetProperty("requestId").GetGuid();
    }

    private static async Task<string> LoginAsync(HttpClient client, string identifier, string password, string identifierType)
    {
        using var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier, password, identifierType }, Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (await JsonAsync(login)).GetProperty("accessToken").GetString()!;
    }

    private static async Task<string> DeliveryCodeAsync(Phase13ApiFixture app, string destination, AuthenticationDeliveryPurpose purpose)
    {
        string text = "";
        await app.WithDbAsync(async db => text = AuthenticationDeliveryTestMailbox.Text(app.Services,
            await db.AuthenticationDeliveries.SingleAsync(m => m.Destination == destination && m.Purpose == purpose, Ct)));
        return Code(text);
    }

    private static string Code(string text) => Regex.Match(text, @"\b[0-9]{6}\b", RegexOptions.CultureInvariant).Value;
    private static string Wrong(string otp) => otp == "000000" ? "111111" : "000000";
    private static async Task<HttpResponseMessage> PostWithKeyAsync(HttpClient client, string path, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await client.SendAsync(request, Ct);
    }
}

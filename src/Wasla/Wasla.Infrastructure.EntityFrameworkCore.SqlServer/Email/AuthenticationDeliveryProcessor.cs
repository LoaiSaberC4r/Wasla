using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text.Json;
using BuildingBlock.Application.Email;
using BuildingBlock.Application.Time;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Features.Notifications;
using Wasla.Application.Features.PatientOnboarding;
using Wasla.Application.Security;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Options;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;

internal sealed class AuthenticationDeliveryProcessor(WaslaDbContext db, IDateTimeProvider clock,
    IOptionsMonitor<PatientAuthenticationOptions> options, IOptionsMonitor<EmailOutboxOptions> emailOptions,
    IOptions<PasswordResetOptions> resetOptions,
    IOptionsMonitor<PatientIdentityOptions> identityOptions, IOptionsMonitor<WhatsAppOptions> whatsappOptions,
    IEmailSender smtp, IWhatsAppReadinessProbe readiness, IWhatsAppSender whatsapp,
    IDataProtectionProvider protection, IPasswordResetProtector protector)
{
    private static readonly Meter Meter = new("Wasla.AuthenticationDelivery");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("authentication_delivery_outcomes");

    public async Task ProcessBatchAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var emailEnabled = emailOptions.CurrentValue.Enabled;
        var candidates = await db.AuthenticationDeliveries.AsNoTracking().Where(m =>
            (m.Status == AuthenticationDeliveryStatus.Pending || m.Status == AuthenticationDeliveryStatus.Processing) &&
            m.DueOnUtc <= now && (m.Channel != VerificationChannel.Email || emailEnabled || m.ExpiresOnUtc <= now))
            .OrderBy(m => m.DueOnUtc).Select(m => m.Id).Take(options.CurrentValue.DeliveryBatchSize).ToArrayAsync(ct);
        foreach (var id in candidates) await ProcessAsync(id, ct);
    }

    private async Task ProcessAsync(Guid id, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var token = Guid.NewGuid();
        var claimed = await db.AuthenticationDeliveries.Where(m => m.Id == id && m.DueOnUtc <= now &&
            (m.Status == AuthenticationDeliveryStatus.Pending || m.Status == AuthenticationDeliveryStatus.Processing))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, AuthenticationDeliveryStatus.Processing)
                .SetProperty(m => m.LeaseId, token).SetProperty(m => m.DueOnUtc, now.AddMinutes(3)), ct);
        if (claimed != 1) return;
        var owned = db.AuthenticationDeliveries.Where(m => m.Id == id && m.LeaseId == token && m.Status == AuthenticationDeliveryStatus.Processing);
        var message = await owned.AsNoTracking().SingleAsync(ct);
        if (message.SubmissionStartedOnUtc is not null)
        {
            await FinishAsync(owned, message, AuthenticationDeliveryStatus.Unknown, ct);
            return;
        }
        var settings = options.CurrentValue;
        var wa = whatsappOptions.CurrentValue;
        if (!Enabled(message, settings) || message.ProtectedPayload is null || message.ExpiresOnUtc <= now)
        {
            await FinishAsync(owned, message, AuthenticationDeliveryStatus.Suppressed, ct);
            return;
        }
        if (message.Channel == VerificationChannel.WhatsApp && (!WhatsAppConfiguration.SupportsAuthenticationTransport(wa) ||
            (await readiness.CheckAsync(wa, ct)).State != WhatsAppReadinessState.Working))
        {
            if (message.ReadinessDeferrals + 1 >= settings.DeliveryMaxReadinessDeferrals)
                await FinishAsync(owned, message, AuthenticationDeliveryStatus.Suppressed, ct);
            else await DeferAsync(owned, message, settings, ct, readinessDelay: true);
            return;
        }

        // The session lock shares the identity writer lock through admission and request initiation only.
        Task<WhatsAppSubmission> submission;
        await using (await NotificationSourceLock.SessionAsync(db, PatientIdentityStore.LockResource, ct))
        {
            now = clock.UtcNow;
            if (!Enabled(message, options.CurrentValue) || message.ExpiresOnUtc <= now || !await LiveSourceAsync(message, now, ct))
            {
                await FinishAsync(owned, message, AuthenticationDeliveryStatus.Suppressed, ct);
                return;
            }
            EmailNotificationContent? payload;
            try
            {
                payload = JsonSerializer.Deserialize<EmailNotificationContent>(AuthenticationOutbox.PayloadProtector(protection, message)
                    .Unprotect(message.ProtectedPayload));
            }
            catch (Exception e) when (e is CryptographicException or JsonException)
            {
                await FinishAsync(owned, message, AuthenticationDeliveryStatus.Failed, ct);
                return;
            }
            if (payload is null)
            {
                await FinishAsync(owned, message, AuthenticationDeliveryStatus.Failed, ct);
                return;
            }
            var admitted = await owned.Where(m => m.DueOnUtc > now && m.SubmissionStartedOnUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.SubmissionStartedOnUtc, now)
                    .SetProperty(m => m.Attempts, m => m.Attempts + 1).SetProperty(m => m.DueOnUtc, now.AddMinutes(3)), ct);
            if (admitted != 1) return;
            submission = SubmitAsync(message, payload, wa, ct);
        }
        var result = await submission;
        if (result.Status == WhatsAppSubmissionStatus.TransientRejection && message.Attempts + 1 < settings.DeliveryMaxAttempts)
        {
            await DeferAsync(owned, message, settings, ct);
            return;
        }
        var status = result.Status switch
        {
            WhatsAppSubmissionStatus.Accepted => AuthenticationDeliveryStatus.Accepted,
            WhatsAppSubmissionStatus.PermanentRejection or WhatsAppSubmissionStatus.TransientRejection => AuthenticationDeliveryStatus.Failed,
            WhatsAppSubmissionStatus.Suppressed => AuthenticationDeliveryStatus.Suppressed,
            _ => AuthenticationDeliveryStatus.Unknown
        };
        await FinishAsync(owned, message, status, ct, result.ProviderMessageId);
    }

    private bool Enabled(AuthenticationDeliveryMessage message, PatientAuthenticationOptions settings) =>
        message.Channel == VerificationChannel.Email ? emailOptions.CurrentValue.Enabled : settings.MobileEnabled && settings.WhatsAppDeliveryEnabled;

    private async Task<WhatsAppSubmission> SubmitAsync(AuthenticationDeliveryMessage message, EmailNotificationContent payload,
        WhatsAppOptions wa, CancellationToken ct)
    {
        try
        {
            if (message.Channel == VerificationChannel.WhatsApp)
            {
                var mobile = PhoneNumberPolicy.Normalize(message.Destination);
                return mobile is null || payload.TextBody is null || wa != whatsappOptions.CurrentValue
                    ? new(WhatsAppSubmissionStatus.Suppressed) : await whatsapp.SendAsync(new(mobile.E164, payload.TextBody), wa, ct);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(1));
            await smtp.SendAsync(new EmailMessage { To = [message.Destination], Subject = payload.Subject,
                HtmlBody = payload.HtmlBody, TextBody = payload.TextBody }, timeout.Token);
            return new(WhatsAppSubmissionStatus.Accepted);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return new(WhatsAppSubmissionStatus.Unknown); }
    }

    private async Task<bool> LiveSourceAsync(AuthenticationDeliveryMessage message, DateTime now, CancellationToken ct)
    {
        if (message.Purpose == AuthenticationDeliveryPurpose.PasswordReset)
        {
            var reset = await db.PasswordResetChallenges.AsNoTracking().SingleOrDefaultAsync(c => c.Id == message.SourceId, ct);
            var user = message.AccountId is { } id ? await db.ApplicationUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct) : null;
            var attempts = user?.UserType == UserType.Patient ? options.CurrentValue.MaximumAttempts : resetOptions.Value.MaximumVerificationAttempts;
            return reset is not null && reset.ApplicationUserId == message.AccountId && reset.Channel == message.Channel &&
                reset.Destination == message.Destination && reset.CanVerify(now, attempts) &&
                AuthenticationProofBinding.MatchesReset(protector, reset, user);
        }
        if (message.Purpose == AuthenticationDeliveryPurpose.ActivationInvitation)
            return await LiveInvitationAsync(message.SourceId, message.Channel, message.Destination, now, ct);
        if (message.Purpose == AuthenticationDeliveryPurpose.SecurityNotice)
            return await db.Set<PatientCredentialChange>().AnyAsync(c => c.Id == message.SourceId && c.AccountId == message.AccountId &&
                c.Stage == PatientCredentialChangeStage.Completed, ct);
        if (message.Purpose == AuthenticationDeliveryPurpose.RecoveryNotice)
            return await db.Set<AccountRecoveryRequest>().AnyAsync(r => r.Id == message.SourceId && r.AccountId == message.AccountId &&
                r.Status == AccountRecoveryStatus.Completed, ct);
        if (message.Purpose is AuthenticationDeliveryPurpose.ConfirmCredential or AuthenticationDeliveryPurpose.VerifyNewCredential)
        {
            var change = await db.Set<PatientCredentialChange>().AsNoTracking().SingleOrDefaultAsync(c => c.ChallengeId == message.SourceId, ct);
            if (change is null || change.AccountId != message.AccountId) return false;
            var existing = message.Purpose == AuthenticationDeliveryPurpose.ConfirmCredential;
            var user = await db.ApplicationUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == change.AccountId, ct);
            return user is { IsActive: true, IsFirstLogin: false, UserType: UserType.Patient } &&
                change.AccountBinding == AuthenticationProofBinding.Account(protector, user) &&
                change.CanVerify(message.SourceId, existing, now, options.CurrentValue.MaximumAttempts) &&
                await db.PatientAccountLinks.AnyAsync(l => l.ApplicationUserId == user.Id, ct) &&
                (existing ? change.TrustedChannel == message.Channel && change.TrustedDestination == message.Destination :
                    change.TargetChannel == message.Channel && change.TargetDestination == message.Destination);
        }

        var expected = message.Purpose switch
        {
            AuthenticationDeliveryPurpose.Registration => PatientOnboardingPurpose.Register,
            AuthenticationDeliveryPurpose.Claim => PatientOnboardingPurpose.Claim,
            AuthenticationDeliveryPurpose.ClaimAccess => PatientOnboardingPurpose.ClaimAccess,
            AuthenticationDeliveryPurpose.ProfileEmailVerification => PatientOnboardingPurpose.EmailChange,
            AuthenticationDeliveryPurpose.ActivationVerification => PatientOnboardingPurpose.Activation,
            AuthenticationDeliveryPurpose.RecoveryIntake => PatientOnboardingPurpose.RecoveryIntake,
            AuthenticationDeliveryPurpose.RecoveryCompletion => PatientOnboardingPurpose.RecoveryCompletion,
            _ => (PatientOnboardingPurpose?)null
        };
        if (expected is null) return false;
        var proof = await db.PatientOnboardingChallenges.AsNoTracking().SingleOrDefaultAsync(c => c.Id == message.SourceId, ct);
        if (proof is null || proof.Purpose != expected || proof.Channel != message.Channel || proof.NormalizedEmail != message.Destination ||
            proof.ApplicationUserId != message.AccountId || !proof.CanVerify(now)) return false;
        if (expected == PatientOnboardingPurpose.Activation)
            return proof.PatientReference is { } invitation && await LiveInvitationAsync(invitation, message.Channel, message.Destination, now, ct);
        if (expected == PatientOnboardingPurpose.ClaimAccess)
            return await db.PatientClaimRequests.AnyAsync(c => c.Id == proof.PatientReference && c.ClaimantChannel == message.Channel &&
                c.ClaimantNormalizedEmail == message.Destination, ct);
        if (expected == PatientOnboardingPurpose.RecoveryCompletion)
        {
            var recovery = await db.Set<AccountRecoveryRequest>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == proof.PatientReference, ct);
            if (recovery is null || recovery.Status != AccountRecoveryStatus.ApprovedPendingVerification || !recovery.IsOpen(now) ||
                recovery.AccountId != message.AccountId || recovery.ReplacementMobile != message.Destination) return false;
            var user = await db.ApplicationUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == recovery.AccountId, ct);
            return user is { IsActive: true, IsFirstLogin: false, UserType: UserType.Patient } &&
                recovery.AccountBinding == AuthenticationProofBinding.Account(protector, user) &&
                await db.PatientAccountLinks.AnyAsync(l => l.Id == recovery.AccountLinkId && l.ApplicationUserId == user.Id && l.PatientId == recovery.PatientId, ct);
        }
        if (expected == PatientOnboardingPurpose.EmailChange)
            return await db.ApplicationUsers.AnyAsync(u => u.Id == proof.ApplicationUserId && u.UserType == UserType.Patient && u.IsActive, ct);
        return true;
    }

    private async Task<bool> LiveInvitationAsync(Guid id, VerificationChannel channel, string destination, DateTime now, CancellationToken ct)
    {
        var invitation = await db.PatientActivationInvitations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (invitation is null || !invitation.CanActivate(now) || invitation.Channel != channel || invitation.NormalizedEmail != destination) return false;
        if (invitation.ClaimRequestId is { } claimId)
        {
            var cutoff = now.AddDays(-identityOptions.CurrentValue.ClaimInactivityExpiryDays);
            var claim = await db.PatientClaimRequests.AsNoTracking().SingleOrDefaultAsync(c => c.Id == claimId && c.Status == PatientClaimStatus.ApprovedPendingActivation &&
                c.ClaimantChannel == channel && c.ClaimantNormalizedEmail == destination && c.LastActivityOnUtc > cutoff &&
                !db.PatientAccountLinks.Any(l => l.PatientId == c.ApprovedTargetPatientId), ct);
            if (claim?.ApprovedTargetPatientId is not { } targetId) return false;
            var target = await db.Patients.AsNoTracking().SingleOrDefaultAsync(p => p.Id == targetId, ct);
            if (target is null || target.DateOfBirth != claim.ApplicantDateOfBirth || target.Gender != claim.ApplicantGender) return false;
            if (claim.ApprovedIdentityBinding is not { } binding) return true;
            var email = PatientIdentityEmail.Normalize(target.Email);
            var owner = email is null ? null : await db.ApplicationUsers.Where(u => u.Email == email).Select(u => (Guid?)u.Id).SingleOrDefaultAsync(ct);
            return binding == AuthenticationProofBinding.ClaimTarget(protector, target, owner);
        }
        return await db.ApplicationUsers.AnyAsync(u => u.Id == invitation.ApplicationUserId && u.UserType == UserType.Patient &&
            !u.IsActive && u.IsFirstLogin && (channel == VerificationChannel.Email ? u.Email == destination : u.PhoneNumber == destination) &&
            db.PatientAccountLinks.Any(l => l.ApplicationUserId == u.Id && l.Source == PatientAccountLinkSource.ReceptionFullRegistration), ct);
    }

    private async Task DeferAsync(IQueryable<AuthenticationDeliveryMessage> owned, AuthenticationDeliveryMessage message,
        PatientAuthenticationOptions settings, CancellationToken ct, bool readinessDelay = false)
    {
        var delay = readinessDelay ? Math.Min(300, settings.DeliveryRetrySeconds * Math.Pow(2, message.ReadinessDeferrals)) : settings.DeliveryRetrySeconds;
        var due = clock.UtcNow.AddSeconds(delay);
        if (due >= message.ExpiresOnUtc)
        {
            await FinishAsync(owned, message, AuthenticationDeliveryStatus.Suppressed, ct);
            return;
        }
        await owned.ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, AuthenticationDeliveryStatus.Pending)
            .SetProperty(m => m.LeaseId, (Guid?)null).SetProperty(m => m.DueOnUtc, due)
            .SetProperty(m => m.ReadinessDeferrals, m => m.ReadinessDeferrals + (readinessDelay ? 1 : 0))
            .SetProperty(m => m.SubmissionStartedOnUtc, (DateTime?)null), ct);
    }

    private async Task FinishAsync(IQueryable<AuthenticationDeliveryMessage> owned, AuthenticationDeliveryMessage message,
        AuthenticationDeliveryStatus status, CancellationToken ct, string? providerMessageId = null)
    {
        var now = clock.UtcNow;
        if (await owned.ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, status).SetProperty(m => m.LeaseId, (Guid?)null)
            .SetProperty(m => m.DueOnUtc, (DateTime?)null).SetProperty(m => m.ProtectedPayload, (string?)null)
            .SetProperty(m => m.ProcessedOnUtc, now)
            .SetProperty(m => m.ProviderMessageId, providerMessageId), ct) == 1)
            Outcomes.Add(1, new KeyValuePair<string, object?>("channel", message.Channel.ToString()),
                new KeyValuePair<string, object?>("purpose", message.Purpose.ToString()), new KeyValuePair<string, object?>("status", status.ToString()));
    }
}

internal sealed partial class AuthenticationDeliveryWorker(IServiceScopeFactory scopes, IOptionsMonitor<PatientAuthenticationOptions> options,
    ILogger<AuthenticationDeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AuthenticationDeliveryProcessor>().ProcessBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { ProcessingFailed(logger); }
            await Task.Delay(TimeSpan.FromSeconds(options.CurrentValue.DeliveryPollingSeconds), stoppingToken);
        }
    }

    [LoggerMessage(EventId = 4691, Level = LogLevel.Warning, Message = "Authentication delivery polling failed. The worker will retry.")]
    private static partial void ProcessingFailed(ILogger logger);
}

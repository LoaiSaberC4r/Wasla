using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Email;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Common;
using Wasla.Domain.Doctors;
using Wasla.Domain.Notifications;
using Wasla.Domain.Patients;
using Wasla.Domain.Subscriptions;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;

public sealed class WhatsAppDeliveryGuard(WaslaDbContext db, NotificationEligibility eligibility,
    WhatsAppConfiguration configuration, IDateTimeProvider clock, SubscriptionEmailGuard subscriptionGuard)
{
    internal static bool SourceAllowed(NotificationEvent source, WhatsAppOptions options)
    {
        var activation = source.SourceType == "Reservation" ? options.Pilot.ActivatedAtUtc : options.Pilot.ExpandedActivatedAtUtc;
        return NotificationPolicy.WhatsAppAllowed(source.EventType) && activation is { Kind: DateTimeKind.Utc } utc &&
            utc >= options.Pilot.ActivatedAtUtc && source.OccurredAtUtc >= utc && source.CreatedAtUtc >= utc &&
            (!NotificationPolicy.Clinical(source.EventType) || options.Privacy.ClinicalReleaseApproved);
    }

    internal async Task<IReadOnlyList<NotificationRecipient>> RecipientsAsync(NotificationEvent source, CancellationToken ct)
    {
        if (source.SourceType == "Reservation" || NotificationPolicy.Clinical(source.EventType))
            return await eligibility.ResolveAsync(source, ct);
        if (source.TargetApplicationUserId is not { } user) return [];
        return [new($"user:{user:N}", user, source.PatientId ?? Guid.Empty, null)];
    }

    internal async Task<(string Phone, Guid? Revision)?> DestinationAsync(NotificationEvent source,
        WhatsAppOptions options, NotificationRecipient recipient, CancellationToken ct)
    {
        var approved = options.Pilot.Allowlist.SingleOrDefault(entry => entry.ApplicationUserId == recipient.UserId &&
            entry.OwnershipVerified && entry.ConsentGranted);
        if (approved is null) return null;

        var account = await db.ApplicationUsers.AsNoTracking().SingleOrDefaultAsync(user => user.Id == approved.ApplicationUserId, ct);
        if (account is null || account.PhoneRevision != approved.PhoneRevision) return null;
        var eligible = account.UserType switch
        {
            UserType.Patient => account.IsActive && !account.IsFirstLogin && approved.PatientId != Guid.Empty &&
                approved.PatientId == recipient.PatientId && (source.SourceType is "Reservation" or "FamilyRelationship" or "PatientClaim" ||
                NotificationPolicy.Clinical(source.EventType) && approved.ClinicalConsentGranted && source.PatientId == recipient.PatientId) &&
                await db.PatientAccountLinks.AnyAsync(l => l.ApplicationUserId == account.Id && l.PatientId == approved.PatientId, ct),
            UserType.Doctor => approved.DoctorId != Guid.Empty && approved.DoctorId == source.DoctorId &&
                source.SourceType is "Doctor" or "DoctorSpecialization" or "Subscription" &&
                (account.IsActive || source.SourceType == "Doctor" && source.EventType is "Doctor.Rejected" or "Doctor.Suspended") &&
                !account.IsFirstLogin && await db.Doctors.AnyAsync(d => d.Id == approved.DoctorId && d.ApplicationUserId == account.Id, ct),
            UserType.Reception => source.SourceType == "Reception" && account.IsActive && approved.ReceptionId == source.SourceId &&
                await db.Receptions.AnyAsync(r => r.Id == approved.ReceptionId && r.ApplicationUserId == account.Id, ct),
            _ => false
        };
        if (!eligible) return null;
        var legacy = source.SourceType == "Reservation" && approved.PatientId != Guid.Empty;
        var phone = WhatsAppPhoneNumber.Destination(account.PhoneNumber, legacy);
        return phone is not null && phone == WhatsAppPhoneNumber.Destination(approved.PhoneNumber, legacy) ? (phone, account.PhoneRevision) : null;
    }

    internal async Task<string?> SourceDenialAsync(NotificationEvent source, NotificationIntent intent, CancellationToken ct)
    {
        var denial = await eligibility.SourceDenialAsync(source, intent, ct);
        if (denial is not null) return denial;
        if (source.SourceType == "Reservation" || NotificationPolicy.Clinical(source.EventType)) return null;

        Guid.TryParseExact(source.SourceEventKey, "N", out var historyId);
        var valid = source.SourceType switch
        {
            "Doctor" => await CurrentDoctorHistoryAsync(source, ct) is { } history && history.Id == historyId,
            "DoctorSpecialization" => await db.DoctorSpecializationRequests.AnyAsync(r => r.Id == source.SourceId &&
                r.DoctorId == source.DoctorId && r.Status == DoctorSpecializationRequestStatus.ModificationRequested &&
                db.Doctors.Any(d => d.Id == r.DoctorId && d.ApplicationUserId == source.TargetApplicationUserId &&
                    (d.ApprovalStatus == DoctorApprovalStatus.Pending || d.ApprovalStatus == DoctorApprovalStatus.Approved)) &&
                db.DoctorSpecializationRequestHistories.Any(h => h.Id == historyId && h.DoctorSpecializationRequestId == r.Id &&
                    h.Action == DoctorSpecializationRequestAction.ModificationRequested && h.RevisionNumber == r.CurrentRevisionNumber), ct),
            "FamilyRelationship" => await db.FamilyRelationshipRequests.AnyAsync(r => r.Id == source.SourceId &&
                r.SubmittedByApplicationUserId == source.TargetApplicationUserId && r.RequesterPatientId == source.PatientId &&
                db.FamilyRelationshipRequestHistories.Any(h => h.Id == historyId && h.RequestId == r.Id &&
                    h.RevisionNumber == r.CurrentRevisionNumber && h.NewStatus == r.Status), ct),
            "PatientClaim" => source.TargetApplicationUserId.HasValue && source.PatientId.HasValue &&
                await db.PatientClaimRequests.AnyAsync(r => r.Id == source.SourceId && r.Status == PatientClaimStatus.Linked &&
                    r.LinkedApplicationUserId == source.TargetApplicationUserId && r.ApprovedTargetPatientId == source.PatientId &&
                    db.PatientClaimHistories.Any(h => h.Id == historyId && h.ClaimRequestId == r.Id &&
                        h.Action == PatientClaimAction.Activated && h.RevisionNumber == r.EvidenceRevision), ct),
            "Reception" => await db.Receptions.AnyAsync(r => r.Id == source.SourceId && r.ApplicationUserId == source.TargetApplicationUserId &&
                r.OwnerDoctorId == source.DoctorId && r.AccountStateRevision == 0 &&
                db.Doctors.Any(d => d.Id == r.OwnerDoctorId && d.ApprovalStatus == DoctorApprovalStatus.Approved) &&
                !db.ReceptionPracticeAssignments.Any(a => a.ReceptionId == r.Id && a.IsActive && db.DoctorPractices.Any(p =>
                    p.Id == a.DoctorPracticeId && p.DoctorId != r.OwnerDoctorId)), ct),
            "Subscription" => await SubscriptionCurrentAsync(source, ct),
            _ => false
        };
        return valid ? null : "WhatsApp.SourceChanged";
    }

    internal async Task<DoctorStatusHistory?> CurrentDoctorHistoryAsync(NotificationEvent source, CancellationToken ct)
    {
        var histories = await (from history in db.DoctorStatusHistories.AsNoTracking()
         join doctor in db.Doctors.AsNoTracking() on history.DoctorId equals doctor.Id
         where doctor.Id == source.SourceId && doctor.ApplicationUserId == source.TargetApplicationUserId && history.ToStatus == doctor.ApprovalStatus
         orderby history.OccurredOnUtc descending, history.Id descending
         select history).Take(2).ToArrayAsync(ct);
        // A timestamp tie provides no reliable ordering between two transitions to the same status.
        return histories.Length == 2 && histories[0].OccurredOnUtc == histories[1].OccurredOnUtc ? null : histories.FirstOrDefault();
    }

    private async Task<bool> SubscriptionCurrentAsync(NotificationEvent source, CancellationToken ct)
    {
        var period = await db.DoctorSubscriptions.AsNoTracking().SingleOrDefaultAsync(p => p.Id == source.SourceId && p.DoctorId == source.DoctorId, ct);
        if (period is null || !await db.Doctors.AnyAsync(d => d.Id == period.DoctorId && d.ApprovalStatus == DoctorApprovalStatus.Approved, ct)) return false;
        var parts = source.SourceRevisionKey.Split(':', 2);
        if (parts.Length != 2 || parts[0] != WhatsAppSourceCapture.SubscriptionRevision(period)) return false;

        var now = clock.UtcNow;
        var isTrial = period.SubscriptionKind == SubscriptionKind.Trial;
        var current = source.EventType switch
        {
            EmailTemplateKeys.TrialStarted or EmailTemplateKeys.TrialExtended or EmailTemplateKeys.TrialReminder =>
                isTrial && period.Status == SubscriptionStatus.Active && period.EndsAtUtc > now,
            EmailTemplateKeys.PaidSubscriptionActivated or EmailTemplateKeys.PaidSubscriptionReminder =>
                period.SubscriptionKind == SubscriptionKind.Paid && period.Status == SubscriptionStatus.Active &&
                period.StartsAtUtc <= now && period.EndsAtUtc > now,
            EmailTemplateKeys.TrialExpired => isTrial && period.Status == SubscriptionStatus.Expired,
            EmailTemplateKeys.SubscriptionExpired => !isTrial && period.Status == SubscriptionStatus.Expired,
            _ => false
        };
        if (!current || await db.NotificationEvents.AnyAsync(e => e.SourceType == "Subscription" && e.SourceId == source.SourceId &&
            e.EventType == source.EventType && e.OccurredAtUtc > source.OccurredAtUtc, ct)) return false;

        if (parts[1].Length != 0 && (!Guid.TryParseExact(parts[1], "N", out var reminderId) ||
            !await db.SubscriptionReminderSchedules.AnyAsync(r => r.Id == reminderId && r.SubscriptionId == period.Id &&
                r.Status == SubscriptionReminderStatus.Queued && r.TrialRevision == period.TrialExtensionCount, ct))) return false;

        if (source.EventType is EmailTemplateKeys.PaidSubscriptionReminder ||
            source.EventType == EmailTemplateKeys.SubscriptionExpired && period.SubscriptionKind == SubscriptionKind.Paid)
            return await subscriptionGuard.DenialAsync(period.Id, ct) is null;
        return true;
    }

    internal async Task<string?> DenialAsync(NotificationDelivery delivery, NotificationEvent source, WhatsAppOutboxMessage message,
        WhatsAppOptions? options, CancellationToken ct)
    {
        if (options is null || configuration.Active(clock.UtcNow) != options) return "WhatsApp.DisabledOrConfigurationChanged";
        if (delivery.Channel != NotificationChannel.WhatsApp || delivery.Status != NotificationDeliveryStatus.Queued ||
            !SourceAllowed(source, options)) return "WhatsApp.SourceIneligible";
        if (delivery.TemplateCode != message.TemplateCode || delivery.TemplateVersion != message.TemplateVersion ||
            message.TemplateVersion != NotificationPolicy.TemplateVersion ||
            !WhatsAppTemplateCatalog.Entries.TryGetValue(WhatsAppTemplateCatalog.ForEvent(message.TemplateCode), out var policy) ||
            policy == WhatsAppTemplatePolicy.Restricted) return "WhatsApp.TemplateUnavailable";

        var intent = await db.NotificationIntents.AsNoTracking().SingleAsync(i => i.Id == delivery.NotificationIntentId, ct);
        var denial = await SourceDenialAsync(source, intent, ct);
        if (denial is not null) return denial;

        var recipient = (await RecipientsAsync(source, ct)).SingleOrDefault(r => r.LogicalKey == delivery.RecipientLogicalKey &&
            r.UserId == delivery.RecipientApplicationUserId && (r.PatientId == Guid.Empty ? (Guid?)null : r.PatientId) == delivery.RecipientPatientId);
        if (recipient is null || await DestinationAsync(source, options, recipient, ct) is not { } destination ||
            destination.Phone != message.PhoneNumber || destination.Revision != message.PhoneRevision)
            return "WhatsApp.RecipientIneligible";
        return null;
    }
}

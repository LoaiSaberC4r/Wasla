using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Common;
using Wasla.Domain.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;

public sealed class WhatsAppDeliveryGuard(WaslaDbContext db, NotificationEligibility eligibility,
    WhatsAppConfiguration configuration, IDateTimeProvider clock)
{
    internal static bool SourceAllowed(NotificationEvent source, WhatsAppOptions options) =>
        source.SourceType == "Reservation" && NotificationPolicy.WhatsAppAllowed(source.EventType) &&
        source.OccurredAtUtc >= options.Pilot.ActivatedAtUtc && source.CreatedAtUtc >= options.Pilot.ActivatedAtUtc;

    internal async Task<(string Phone, Guid? Revision)?> DestinationAsync(
        WhatsAppOptions options, NotificationRecipient recipient, CancellationToken ct)
    {
        var approved = options.Pilot.Allowlist.SingleOrDefault(entry => entry.ApplicationUserId == recipient.UserId &&
            entry.PatientId == recipient.PatientId && entry.OwnershipVerified && entry.ConsentGranted);
        if (approved is null) return null;

        var account = await (from user in db.ApplicationUsers.AsNoTracking()
                             join link in db.PatientAccountLinks.AsNoTracking() on user.Id equals link.ApplicationUserId
                             where user.Id == approved.ApplicationUserId && link.PatientId == approved.PatientId &&
                                 user.IsActive && !user.IsFirstLogin && user.UserType == UserType.Patient
                             select new { user.PhoneNumber, user.PhoneRevision }).SingleOrDefaultAsync(ct);
        if (account is null || account.PhoneRevision != approved.PhoneRevision) return null;
        var phone = WhatsAppPhoneNumber.Normalize(account.PhoneNumber);
        return phone is not null && phone == WhatsAppPhoneNumber.Normalize(approved.PhoneNumber) ? (phone, account.PhoneRevision) : null;
    }

    internal async Task<string?> DenialAsync(NotificationDelivery delivery, NotificationEvent source, WhatsAppOutboxMessage message,
        WhatsAppOptions? options, CancellationToken ct)
    {
        if (options is null || configuration.Active(clock.UtcNow) != options) return "WhatsApp.DisabledOrConfigurationChanged";
        if (delivery.Channel != NotificationChannel.WhatsApp || delivery.Status != NotificationDeliveryStatus.Queued ||
            !SourceAllowed(source, options)) return "WhatsApp.SourceIneligible";

        var intent = await db.NotificationIntents.AsNoTracking().SingleAsync(i => i.Id == delivery.NotificationIntentId, ct);
        var denial = await eligibility.SourceDenialAsync(source, intent, ct);
        if (denial is not null) return denial;

        var recipient = (await eligibility.ResolveAsync(source, ct)).SingleOrDefault(r => r.LogicalKey == delivery.RecipientLogicalKey &&
            r.UserId == delivery.RecipientApplicationUserId && r.PatientId == delivery.RecipientPatientId);
        if (recipient is null || await DestinationAsync(options, recipient, ct) is not { } destination ||
            destination.Phone != message.PhoneNumber || destination.Revision != message.PhoneRevision)
            return "WhatsApp.RecipientIneligible";
        return null;
    }
}

using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Notifications;
using Wasla.Domain.Reservations;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;

public sealed partial class NotificationDispatchProcessor(WaslaDbContext db, NotificationEligibility eligibility, IEmailOutbox email,
    IEmailNotificationFactory emailFactory, IDateTimeProvider clock, IOptions<NotificationOptions> options, ILogger<NotificationDispatchProcessor> logger,
    WhatsAppConfiguration whatsAppConfiguration, WhatsAppDeliveryGuard whatsAppGuard, WhatsAppOutbox whatsAppOutbox)
{
    private static readonly NotificationChannel[] ExistingChannels = [NotificationChannel.Email, NotificationChannel.InApp];
    private static readonly Meter Meter = new("Wasla.Notifications", "1.0");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("notification_dispatch_total");

    public async Task<int> ProcessBatchAsync(CancellationToken ct = default)
    {
        if (!options.Value.Enabled || !options.Value.DispatchEnabled) return 0;
        var now = clock.UtcNow;
        await db.NotificationIntents.Where(i => i.Status == NotificationIntentStatus.Processing && i.LeaseUntilUtc <= now && i.AttemptCount >= options.Value.MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, NotificationIntentStatus.Failed).SetProperty(i => i.ProcessingToken, (Guid?)null)
                .SetProperty(i => i.LeaseUntilUtc, (DateTime?)null).SetProperty(i => i.SkipReasonCode, "Dispatch.AttemptsExhausted"), ct);
        var ids = await db.NotificationIntents.AsNoTracking().Where(i =>
            i.Status == NotificationIntentStatus.Scheduled && i.DueAtUtc <= now && (i.NextAttemptOnUtc == null || i.NextAttemptOnUtc <= now) ||
            i.Status == NotificationIntentStatus.Processing && i.LeaseUntilUtc <= now)
            .OrderBy(i => i.DueAtUtc).ThenBy(i => i.Id).Select(i => i.Id).Take(options.Value.BatchSize).ToArrayAsync(ct);
        var token = Guid.NewGuid(); var lease = now.AddSeconds(options.Value.ClaimLeaseSeconds);
        // Conditional UPDATE is the durable claim; candidate reads never confer ownership.
        await db.NotificationIntents.Where(i => ids.Contains(i.Id) &&
            (i.Status == NotificationIntentStatus.Scheduled && (i.NextAttemptOnUtc == null || i.NextAttemptOnUtc <= now) ||
                i.Status == NotificationIntentStatus.Processing && i.LeaseUntilUtc <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, NotificationIntentStatus.Processing)
                .SetProperty(i => i.ProcessingToken, token).SetProperty(i => i.LeaseUntilUtc, lease)
                .SetProperty(i => i.AttemptCount, i => i.AttemptCount + 1), ct);
        var claimed = await (from intent in db.NotificationIntents.AsNoTracking()
                             join source in db.NotificationEvents.AsNoTracking() on intent.NotificationEventId equals source.Id
                             where intent.ProcessingToken == token && intent.Status == NotificationIntentStatus.Processing
                             orderby intent.DueAtUtc, intent.Id
                             select new { intent.Id, Source = source }).ToArrayAsync(ct);
        foreach (var item in claimed)
        {
            var id = item.Id;
            try { await DispatchAsync(id, token, item.Source, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                db.ChangeTracker.Clear();
                var next = clock.UtcNow.AddMinutes(1);
                await db.NotificationIntents.Where(i => i.Id == id && i.ProcessingToken == token && i.Status == NotificationIntentStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, i => i.AttemptCount >= options.Value.MaxAttempts ? NotificationIntentStatus.Failed : NotificationIntentStatus.Scheduled)
                        .SetProperty(i => i.NextAttemptOnUtc, next).SetProperty(i => i.ProcessingToken, (Guid?)null)
                        .SetProperty(i => i.LeaseUntilUtc, (DateTime?)null).SetProperty(i => i.SkipReasonCode, "Dispatch.Failed"), ct);
                Outcome(logger, "Failed", "Dispatch.Failed"); Outcomes.Add(1, new KeyValuePair<string, object?>("status", "Failed"));
                NotificationTelemetry.Record(logger, "notification.dispatch.failed", "Unavailable", null, "Failed", "Dispatch.Failed");
            }
        }
        return claimed.Length;
    }

    private async Task DispatchAsync(Guid id, Guid token, NotificationEvent source, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await NotificationSourceLock.AcquireAsync(db, NotificationSourceLock.Resource(source), "Transaction", ct);
        // The source lock can outlast a claim lease; verify ownership again after admission.
        var intent = await db.NotificationIntents.SingleAsync(i => i.Id == id, ct);
        if (intent.ProcessingToken != token || intent.Status != NotificationIntentStatus.Processing || intent.LeaseUntilUtc <= clock.UtcNow) return;
        NotificationTelemetry.Record(logger, "notification.dispatch.started", source.EventType, null, "Processing");
        NotificationTelemetry.DispatchLag(clock.UtcNow - intent.DueAtUtc);
        var denial = await eligibility.SourceDenialAsync(source, intent, ct);
        if (denial is not null)
        {
            intent.Finish(NotificationIntentStatus.Skipped, clock.UtcNow, denial);
        }
        else
        {
            var recipients = NotificationPolicy.WhatsAppOnly(source.EventType) ? [] : await eligibility.ResolveAsync(source, ct);
            var userIds = recipients.Where(recipient => recipient.UserId.HasValue)
                .Select(recipient => recipient.UserId!.Value).Distinct().ToArray();
            var preferences = userIds.Length == 0 ? new Dictionary<(Guid, NotificationChannel), NotificationPreference>() :
                await db.NotificationPreferences.AsNoTracking()
                    .Where(p => userIds.Contains(p.ApplicationUserId) && p.Category == source.Category && ExistingChannels.Contains(p.Channel))
                    .ToDictionaryAsync(p => (p.ApplicationUserId, p.Channel), ct);
            var deliveries = new List<(NotificationRecipient Recipient, NotificationDelivery Delivery)>();
            foreach (var recipient in recipients)
            {
                foreach (var channel in ExistingChannels)
                {
                    if (channel == NotificationChannel.Email && (!NotificationPolicy.EmailAllowed(source.EventType) || source.LegacyEmailOwned)) continue;
                    var delivery = new NotificationDelivery(source, intent, channel, recipient.LogicalKey, recipient.UserId,
                        recipient.PatientId == Guid.Empty ? null : recipient.PatientId, clock.UtcNow);
                    deliveries.Add((recipient, delivery));
                }
            }

            var existing = await ExistingDeliveryKeysAsync(deliveries.Select(candidate => candidate.Delivery), ct);
            var emails = new List<QueueEmailMessage>();
            Task<Reservation?>? reservationQuery = null;
            Task<Reservation?> LoadReservationAsync() => reservationQuery ??= source.SourceType == "Reservation"
                ? db.Reservations.AsNoTracking().SingleOrDefaultAsync(r => r.Id == source.SourceId, ct)
                : Task.FromResult<Reservation?>(null);

            foreach (var (recipient, delivery) in deliveries)
            {
                if (!existing.Add(delivery.LogicalDeliveryKey)) continue;
                var channel = delivery.Channel;
                db.NotificationDeliveries.Add(delivery);
                var preference = recipient.UserId is { } user ? preferences.GetValueOrDefault((user, channel)) : null;
                var policy = eligibility.EvaluateChannel(source, recipient, channel, preference);
                if (policy.Denial is { } reason)
                {
                    delivery.Suppress(reason);
                    NotificationTelemetry.Record(logger, reason == "Preference.Disabled" ? "notification.preference.suppressed" : "notification.recipient.denied", source.EventType, channel, "Suppressed", reason);
                    continue;
                }
                switch (channel)
                {
                    case NotificationChannel.InApp:
                        db.UserNotifications.Add(new UserNotification(source, delivery, clock.UtcNow));
                        break;
                    case NotificationChannel.Email:
                        var reservation = await LoadReservationAsync();
                        var model = SelectEmailModel(delivery.TemplateCode, delivery.TemplateVersion, reservation) with
                        {
                            Language = NotificationPolicy.Language(policy.Language) == "en"
                                ? EmailLanguageMode.English : EmailLanguageMode.Arabic
                        };
                        var rendered = await emailFactory.CreateAsync(model, ct);
                        var key = delivery.LogicalDeliveryKey;
                        if (source.EventType is "Reservation.Created" or "Reservation.Rescheduled" or "Reservation.Cancelled")
                        {
                            var name = source.EventType[12..].ToLowerInvariant();
                            if (source.EventType == "Reservation.Cancelled" && reservation?.CancellationReasonCode == "DoctorSuspended") name = "doctor-suspended";
                            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recipient.TrustedEmail!)))[..12];
                            key = $"reservation-{name}:{source.SourceId:N}:{source.SourceEventKey}:{hash}";
                        }
                        emails.Add(new QueueEmailMessage(key, recipient.TrustedEmail!, rendered.Subject, rendered.HtmlBody, rendered.TextBody, delivery.Id));
                        break;
                }
                delivery.Queue(clock.UtcNow);
            }
            await email.QueueManyAsync(emails, ct);
            var whatsAppQueued = await TryQueueWhatsAppAsync(source, intent, recipients, LoadReservationAsync, ct);
            intent.Finish(NotificationIntentStatus.Dispatched, clock.UtcNow, recipients.Count == 0 && !whatsAppQueued ? "Recipient.NoneEligible" : null);
        }
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        var status = intent.Status.ToString();
        NotificationTelemetry.Record(logger, intent.Status == NotificationIntentStatus.Skipped ? "notification.intent.skipped" : "notification.dispatch.completed", source.EventType, null, status, intent.SkipReasonCode ?? "None");
        foreach (var delivery in db.NotificationDeliveries.Local.Where(d => d.NotificationEventId == source.Id && d.Status == NotificationDeliveryStatus.Queued))
            NotificationTelemetry.Record(logger, delivery.Channel switch
            {
                NotificationChannel.Email => "notification.delivery.email.queued",
                NotificationChannel.InApp => "notification.delivery.inapp.created",
                _ => "notification.delivery.whatsapp.queued"
            }, source.EventType, delivery.Channel, "Queued");
        Outcome(logger, status, intent.SkipReasonCode ?? "Dispatch.Recorded");
        Outcomes.Add(1, new KeyValuePair<string, object?>("status", status));
    }

    private async Task<HashSet<string>> ExistingDeliveryKeysAsync(IEnumerable<NotificationDelivery> deliveries, CancellationToken ct)
    {
        var keys = deliveries.Select(delivery => delivery.LogicalDeliveryKey).Distinct().ToArray();
        if (keys.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        return (await db.NotificationDeliveries.AsNoTracking().Where(d => keys.Contains(d.LogicalDeliveryKey))
            .Select(d => d.LogicalDeliveryKey).ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<bool> TryQueueWhatsAppAsync(NotificationEvent source, NotificationIntent intent,
        IReadOnlyList<NotificationRecipient> resolvedRecipients, Func<Task<Reservation?>> loadReservation, CancellationToken ct)
    {
        if (!whatsAppGuard.NotificationsEnabled || !NotificationPolicy.WhatsAppAllowed(source.EventType)) return false;
        WhatsAppOptions? whatsapp;
        try { whatsapp = whatsAppConfiguration.Active(clock.UtcNow); }
        catch (Exception ex) when (ex is IOException or TypeLoadException or TypeInitializationException or InvalidOperationException)
        {
            var failureType = ex.GetType().Name;
            Outcome(logger, "WhatsAppUnavailable", failureType);
            return false;
        }
        if (whatsapp is null || !WhatsAppDeliveryGuard.SourceAllowed(source, whatsapp) ||
            await whatsAppGuard.SourceDenialAsync(source, intent, sourceValidated: true, ct) is not null) return false;
        var recipients = source.SourceType == "Reservation" || NotificationPolicy.Clinical(source.EventType)
            ? resolvedRecipients : await whatsAppGuard.RecipientsAsync(source, ct);
        if (recipients.Count == 0) return false;
        var reactivated = source.EventType == "Doctor.Approved" &&
            (await whatsAppGuard.CurrentDoctorHistoryAsync(source, ct))?.FromStatus == Wasla.Domain.Common.DoctorApprovalStatus.Suspended;
        // Retain persisted reservation template codes. The catalog maps their customer-facing identities.
        var template = source.SourceType == "Reservation" ? source.EventType : WhatsAppTemplateCatalog.ForEvent(source.EventType, reactivated);
        var data = await WhatsAppDataAsync(source, loadReservation);
        var candidates = recipients.Select(recipient => (Recipient: recipient, Delivery: new NotificationDelivery(
            source, intent, NotificationChannel.WhatsApp, recipient.LogicalKey, recipient.UserId,
            recipient.PatientId == Guid.Empty ? null : recipient.PatientId, clock.UtcNow, template))).ToArray();
        var existing = await ExistingDeliveryKeysAsync(candidates.Select(candidate => candidate.Delivery), ct);
        var userIds = recipients.Where(recipient => recipient.UserId.HasValue)
            .Select(recipient => recipient.UserId!.Value).Distinct().ToArray();
        var preferences = userIds.Length == 0 ? [] : await db.NotificationPreferences.AsNoTracking()
            .Where(p => userIds.Contains(p.ApplicationUserId))
            .OrderByDescending(p => p.UpdatedAtUtc).ThenBy(p => p.Category).ThenBy(p => p.Channel).ToArrayAsync(ct);
        var languages = preferences.GroupBy(p => p.ApplicationUserId)
            .ToDictionary(group => group.Key, group => group.First().PreferredLanguage);
        var destinations = await whatsAppGuard.DestinationsAsync(source,
            candidates.Where(candidate => !existing.Contains(candidate.Delivery.LogicalDeliveryKey))
                .Select(candidate => candidate.Recipient).ToArray(), ct);
        var queued = false;
        foreach (var (recipient, delivery) in candidates)
        {
            if (existing.Contains(delivery.LogicalDeliveryKey) ||
                !destinations.TryGetValue(recipient, out var destination)) continue;
            var now = clock.UtcNow;
            var language = recipient.UserId is { } user ? languages.GetValueOrDefault(user) : null;
            try { whatsAppOutbox.Queue(delivery, destination.Phone, destination.Revision, NotificationPolicy.Language(language), data, now); }
            catch (ArgumentException) { Outcome(logger, "WhatsAppUnavailable", "WhatsApp.TemplateUnavailable"); continue; }
            existing.Add(delivery.LogicalDeliveryKey);
            db.NotificationDeliveries.Add(delivery);
            delivery.Queue(now);
            queued = true;
        }
        return queued;
    }

    private static async Task<WhatsAppTemplateData> WhatsAppDataAsync(NotificationEvent source, Func<Task<Reservation?>> loadReservation)
    {
        if (source.SourceType == "Reservation")
        {
            var reservation = await loadReservation() ?? throw new InvalidOperationException("Notification.SourceUnavailable");
            return new WhatsAppReservationData(reservation.ReservationReference, reservation.ScheduledLocalDateTime);
        }
        if (source.SourceType == "Subscription" && source.WhatsAppPresentation is { } snapshot &&
            JsonSerializer.Deserialize<WhatsAppSubscriptionData>(snapshot) is { } data) return data;
        return new WhatsAppGenericData();
    }

    private static EmailTemplateModel SelectEmailModel(string code, int version, Reservation? reservation)
    {
        if (version != NotificationPolicy.TemplateVersion || !NotificationPolicy.EmailAllowed(code))
            throw new ArgumentException("Notification.TemplateUnavailable");
        if (NotificationPolicy.Clinical(code)) return new MedicalUpdateAvailableEmail();
        if (reservation is null) throw new InvalidOperationException("Notification.SourceUnavailable");

        var reference = reservation.ReservationReference;
        var appointment = reservation.ScheduledLocalDateTime;
        return code switch
        {
            "Reservation.Created" => new ReservationConfirmedEmail(reference, appointment),
            "Reservation.Rescheduled" => new ReservationRescheduledEmail(reference, appointment),
            "Reservation.Cancelled" => new ReservationCancelledEmail(reference, appointment),
            "Appointment.ReminderDue" => new AppointmentReminderEmail(reference, appointment),
            "Reservation.RestoredFromNoShow" => new ReservationRestoredEmail(reference, appointment),
            _ => throw new ArgumentException("Notification.TemplateUnavailable")
        };
    }

    [LoggerMessage(EventId = 4700, Level = LogLevel.Information, Message = "Notification dispatch {Status}; {ReasonCode}.")]
    private static partial void Outcome(ILogger logger, string status, string reasonCode);
}

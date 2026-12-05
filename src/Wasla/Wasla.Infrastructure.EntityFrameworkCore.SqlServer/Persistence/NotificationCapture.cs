using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Wasla.Domain.Notifications;
using Wasla.Domain.Reservations;
using Wasla.Domain.Doctors;
using Wasla.Domain.Common;
using Wasla.Domain.Medications;
using Wasla.Domain.Labs;
using Wasla.Domain.Radiology;
using Wasla.Domain.Diagnostics;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

public sealed partial class WaslaDbContext
{
    private bool NotificationCaptureEnabled => notificationOptions?.Value.Enabled ?? true;
    private static bool HasNotificationSourceChanges(IEnumerable<EntityEntry> entries) => entries.Any(e => e.State is EntityState.Added or EntityState.Modified &&
        (e.Entity is Reservation or Doctor or Prescription or LabRequest or RadiologyRequest or LabResult or RadiologyResult || IsWhatsAppWorkflowSource(e.Entity)));

    private async Task CaptureNotificationsAsync(EntityEntry[] entries, CancellationToken ct)
    {
        if (entries.Any(e => e.State is EntityState.Modified or EntityState.Deleted &&
            e.Entity is NotificationEvent or NotificationVerifiedContact or PlatformNotificationSettingsAudit or NotificationAudit))
            throw new InvalidOperationException("Notification event and audit history is immutable.");
        if (!NotificationCaptureEnabled) return;
        var sources = entries.Where(e => e.State is EntityState.Added or EntityState.Modified).Select(e => e.Entity).ToArray();
        // Acquire in a stable order. Workers take the identical resource before source revalidation.
        var histories = entries.Where(e => e.State == EntityState.Added).Select(e => e.Entity)
            .OfType<ReservationHistory>().ToLookup(h => h.ReservationId);
        var reservations = sources.OfType<Reservation>().OrderBy(r => r.Id).ToArray();
        foreach (var r in reservations)
            await NotificationSourceLock.AcquireAsync(this, NotificationSourceLock.Resource("Reservation", r.Id), "Transaction", ct);
        await CaptureWhatsAppWorkflowSourcesAsync(sources, ct);
        var candidates = new List<(NotificationEvent Event, DateTime? Due, DateTime? Appointment, int? Lead, long? Settings)>();
        void Stage(string type, string source, Guid id, string key, string revision, Guid? patient,
            Guid? doctor, Guid? practice, Guid? user, DateTime now, bool legacy = false, DateTime? due = null,
            DateTime? appointment = null, int? lead = null, long? settings = null)
        {
            var notification = new NotificationEvent(type, source, id, key, revision, patient, doctor, practice, user,
                DateTime.SpecifyKind(now, DateTimeKind.Utc), legacy);
            candidates.Add((notification, due, appointment, lead, settings));
        }

        var withNewHistory = reservations.Where(r => histories.Contains(r.Id)).ToArray();
        var revisions = withNewHistory.ToDictionary(r => r.Id,
            Wasla.Application.Features.Notifications.AppointmentRevisionIdentity.Current);
        foreach (var ids in withNewHistory.Where(r => revisions[r.Id] is null).Select(r => r.Id).Chunk(200))
        {
            var legacy = await Reservations.AsNoTracking().Where(r => ids.Contains(r.Id)).Select(r => new
            {
                r.Id,
                Revision = Set<ReservationHistory>().Where(h => h.ReservationId == r.Id &&
                    (h.EventType == ReservationHistoryEventType.Created ||
                        h.EventType == ReservationHistoryEventType.Rescheduled && h.NewScheduledStartUtc == r.ScheduledStartUtc))
                    .OrderByDescending(h => h.EventType).ThenByDescending(h => h.OccurredOnUtc).ThenByDescending(h => h.Id)
                    .Select(h => (Guid?)h.Id).FirstOrDefault()
            }).ToArrayAsync(ct);
            foreach (var item in legacy)
                revisions[item.Id] = item.Revision?.ToString("N");
        }

        var reminderSources = reservations.Where(r => histories[r.Id].Any(h => h.EventType is
            ReservationHistoryEventType.Cancelled or ReservationHistoryEventType.Rescheduled or ReservationHistoryEventType.Expired or
            ReservationHistoryEventType.ConvertedToTicket or ReservationHistoryEventType.RestoredFromNoShow))
            .Select(r => r.Id).ToArray();
        var pendingReminders = new List<(Guid ReservationId, NotificationIntent Intent)>();
        foreach (var ids in reminderSources.Chunk(200))
        {
            var rows = await (from e in NotificationEvents
                join intent in NotificationIntents on e.Id equals intent.NotificationEventId
                where e.SourceType == "Reservation" && ids.Contains(e.SourceId) && e.EventType == "Appointment.ReminderDue" &&
                    (intent.Status == NotificationIntentStatus.Scheduled || intent.Status == NotificationIntentStatus.Processing)
                select new { e.SourceId, Intent = intent }).ToArrayAsync(ct);
            pendingReminders.AddRange(rows.Select(row => (row.SourceId, row.Intent)));
        }
        var reminders = pendingReminders.ToLookup(row => row.ReservationId, row => row.Intent);
        var settings = reservations.Any(r => r.Status == ReservationStatus.Active && histories[r.Id].Any(h =>
                h.EventType is ReservationHistoryEventType.Created or ReservationHistoryEventType.Rescheduled))
            ? await PlatformNotificationSettings.AsNoTracking().SingleOrDefaultAsync(ct) ?? new PlatformNotificationSettings()
            : null;
        foreach (var r in withNewHistory)
        {
            var revision = revisions[r.Id];
            if (revision is null) continue;
            foreach (var history in histories[r.Id])
            {
                var type = history.EventType == ReservationHistoryEventType.ConvertedToTicket ? "Patient.CheckedIn" : $"Reservation.{history.EventType}";
                var legacy = history.EventType is ReservationHistoryEventType.Created or ReservationHistoryEventType.Cancelled or ReservationHistoryEventType.Rescheduled &&
                    !(notificationOptions?.Value.OwnReservationEmails ?? false);
                Stage(type, "Reservation", r.Id, history.Id.ToString("N"), revision, r.PatientId, r.DoctorId,
                    r.DoctorPracticeId, null, history.OccurredOnUtc, legacy);
                if (history.EventType is ReservationHistoryEventType.Created or ReservationHistoryEventType.Cancelled)
                    Stage(history.EventType == ReservationHistoryEventType.Created ? "Doctor.NewBooking" : "Doctor.BookingCancelled",
                        "Reservation", r.Id, history.Id.ToString("N"), revision, null, r.DoctorId, r.DoctorPracticeId, null, history.OccurredOnUtc);
                if (history.EventType is ReservationHistoryEventType.Cancelled or ReservationHistoryEventType.Rescheduled or ReservationHistoryEventType.Expired or ReservationHistoryEventType.ConvertedToTicket)
                {
                    foreach (var intent in reminders[r.Id])
                        intent.Finish(NotificationIntentStatus.Cancelled, history.OccurredOnUtc, "Source.Changed");
                }
                if (history.EventType == ReservationHistoryEventType.RestoredFromNoShow)
                {
                    foreach (var intent in reminders[r.Id].Where(i => i.DueAtUtc <= history.OccurredOnUtc))
                        intent.Finish(NotificationIntentStatus.Cancelled, history.OccurredOnUtc, "Reminder.RestoredAfterDue");
                }
                if (history.EventType is ReservationHistoryEventType.Created or ReservationHistoryEventType.Rescheduled &&
                    settings is { AppointmentReminderEnabled: true } && r.Status == ReservationStatus.Active)
                {
                    var due = NotificationPolicy.ReminderDue(r.ScheduledStartUtc, settings.ReminderLeadMinutes);
                    if (history.OccurredOnUtc < due)
                        Stage("Appointment.ReminderDue", "Reservation", r.Id, revision, revision, r.PatientId, r.DoctorId,
                            r.DoctorPracticeId, null, history.OccurredOnUtc, due: due, appointment: r.ScheduledStartUtc,
                            lead: settings.ReminderLeadMinutes, settings: settings.Version);
                }
            }
        }
        var doctorHistories = entries.Where(e => e.State == EntityState.Added).Select(e => e.Entity)
            .OfType<DoctorStatusHistory>().ToLookup(h => h.DoctorId);
        foreach (var doctor in sources.OfType<Doctor>())
            foreach (var h in doctorHistories[doctor.Id])
            {
                var type = h.ToStatus switch
                {
                    DoctorApprovalStatus.Approved => "Doctor.Approved",
                    DoctorApprovalStatus.Rejected => "Doctor.Rejected",
                    DoctorApprovalStatus.Suspended => "Doctor.Suspended",
                    DoctorApprovalStatus.Pending when h.FromStatus is null => "Doctor.RegistrationReceived",
                    _ => null
                };
                if (type is not null) Stage(type, "Doctor", doctor.Id, h.Id.ToString("N"), h.Id.ToString("N"), null, doctor.Id,
                    null, doctor.ApplicationUserId, h.OccurredOnUtc, true);
            }
        foreach (var p in sources.OfType<Prescription>())
            foreach (var v in p.Versions.Where(v => v.Status == PrescriptionVersionStatus.Finalized && Entry(v).State is EntityState.Added or EntityState.Modified))
                Stage("Prescription.Available", "Prescription", p.Id, v.Id.ToString("N"), v.Id.ToString("N"), p.PatientId, p.DoctorId, null, null, v.FinalizedAtUtc!.Value);
        foreach (var r in sources.OfType<LabRequest>().Where(r => r.Status != DiagnosticRequestStatus.Draft))
            foreach (var h in r.History.Where(h => h.Action == "Published" && Entry(h).State is EntityState.Added or EntityState.Detached))
                Stage("Lab.RequestAvailable", "LabRequest", r.Id, h.Id.ToString("N"), h.Id.ToString("N"), r.PatientId, r.DoctorId, r.DoctorPracticeId, null, h.OccurredAtUtc);
        foreach (var r in sources.OfType<RadiologyRequest>().Where(r => r.Status != DiagnosticRequestStatus.Draft))
            foreach (var h in r.History.Where(h => h.Action == "Published" && Entry(h).State is EntityState.Added or EntityState.Detached))
                Stage("Radiology.RequestAvailable", "RadiologyRequest", r.Id, h.Id.ToString("N"), h.Id.ToString("N"), r.PatientId, r.DoctorId, r.DoctorPracticeId, null, h.OccurredAtUtc);
        foreach (var r in sources.OfType<LabResult>())
            foreach (var h in r.History.Where(h => Entry(h).State == EntityState.Added))
            {
                var type = h.Action switch { "Recorded" => "Lab.OfficialResultAvailable", "Corrected" => "DiagnosticResult.Corrected", "Voided" => "DiagnosticResult.Voided", _ => null };
                if (type is not null) Stage(type, "LabResult", r.Id, h.Id.ToString("N"), r.Versions.OrderBy(v => v.VersionNumber).Last().Id.ToString("N"), r.PatientId, r.DoctorId, r.DoctorPracticeId, null, h.OccurredAtUtc);
            }
        foreach (var r in sources.OfType<RadiologyResult>())
            foreach (var h in r.History.Where(h => Entry(h).State == EntityState.Added))
            {
                var type = h.Action switch { "Recorded" => "Radiology.OfficialResultAvailable", "Corrected" => "DiagnosticResult.Corrected", "Voided" => "DiagnosticResult.Voided", _ => null };
                if (type is not null) Stage(type, "RadiologyResult", r.Id, h.Id.ToString("N"), r.Versions.OrderBy(v => v.VersionNumber).Last().Id.ToString("N"), r.PatientId, r.DoctorId, r.DoctorPracticeId, null, h.OccurredAtUtc);
            }

        if (candidates.Count == 0) return;
        var existing = NotificationEvents.Local.Select(e => e.IdempotencyKey).ToHashSet(StringComparer.Ordinal);
        var requested = candidates.Select(c => c.Event.IdempotencyKey).Distinct(StringComparer.Ordinal).Where(key => !existing.Contains(key));
        foreach (var keys in requested.ToArray().Chunk(200))
            existing.UnionWith(await NotificationEvents.AsNoTracking().Where(e => keys.Contains(e.IdempotencyKey))
                .Select(e => e.IdempotencyKey).ToArrayAsync(ct));
        foreach (var item in candidates)
            if (existing.Add(item.Event.IdempotencyKey))
                PersistNotification(item.Event, item.Due, item.Appointment, item.Lead, item.Settings);
    }

    private async Task AddNotificationAsync(string type, string source, Guid id, string key, string revision, Guid? patient,
        Guid? doctor, Guid? practice, Guid? user, DateTime now, bool legacy = false, DateTime? due = null,
        DateTime? appointment = null, int? lead = null, long? settings = null, string? whatsAppPresentation = null, CancellationToken ct = default)
    {
        var e = new NotificationEvent(type, source, id, key, revision, patient, doctor, practice, user, DateTime.SpecifyKind(now, DateTimeKind.Utc), legacy, whatsAppPresentation);
        if (NotificationEvents.Local.Any(x => x.IdempotencyKey == e.IdempotencyKey) || await NotificationEvents.AnyAsync(x => x.IdempotencyKey == e.IdempotencyKey, ct)) return;
        PersistNotification(e, due, appointment, lead, settings);
    }

    private void PersistNotification(NotificationEvent e, DateTime? due, DateTime? appointment, int? lead, long? settings)
    {
        NotificationEvents.Add(e); NotificationIntents.Add(new NotificationIntent(e, due ?? e.OccurredAtUtc, appointment, lead, settings));
        NotificationTelemetry.Record(notificationLogger, "notification.event.captured", e.EventType, null, "Staged");
        NotificationTelemetry.Record(notificationLogger, "notification.intent.scheduled", e.EventType, null, "Staged");
    }
}

using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Doctors;
using Wasla.Domain.Families;
using Wasla.Domain.Patients;
using Wasla.Domain.Practices;
using Wasla.Domain.Subscriptions;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

public sealed partial class WaslaDbContext
{
    private static bool IsWhatsAppWorkflowSource(object source) =>
        source is FamilyRelationshipRequest or DoctorSpecializationRequest or PatientClaimRequest or Reception;

    private async Task CaptureWhatsAppWorkflowSourcesAsync(object[] sources, CancellationToken ct)
    {
        var locks = sources.Select(source => source switch
        {
            Doctor doctor => NotificationSourceLock.Resource("Doctor", doctor.Id),
            DoctorSpecializationRequest request => NotificationSourceLock.Resource("DoctorSpecialization", request.Id),
            FamilyRelationshipRequest request => NotificationSourceLock.Resource("FamilyRelationship", request.Id),
            PatientClaimRequest claim => NotificationSourceLock.Resource("PatientClaim", claim.Id),
            Reception reception => NotificationSourceLock.Resource("Reception", reception.Id),
            _ => null
        }).Where(key => key is not null).Order(StringComparer.Ordinal);
        foreach (var key in locks)
            await NotificationSourceLock.AcquireAsync(this, key!, "Transaction", ct);

        var specializationHistory = Added<DoctorSpecializationRequestHistory>().ToLookup(h => h.DoctorSpecializationRequestId);
        foreach (var request in sources.OfType<DoctorSpecializationRequest>())
        foreach (var history in specializationHistory[request.Id].Where(h => h.Action == DoctorSpecializationRequestAction.ModificationRequested))
        {
            var doctor = Doctors.Local.SingleOrDefault(d => d.Id == request.DoctorId) ??
                await Doctors.AsNoTracking().SingleOrDefaultAsync(d => d.Id == request.DoctorId, ct);
            if (doctor is not null)
                await AddNotificationAsync("Doctor.SpecializationChangesRequested", "DoctorSpecialization", request.Id, history.Id.ToString("N"),
                    history.Id.ToString("N"), null, doctor.Id, null, doctor.ApplicationUserId, history.PerformedOnUtc, ct: ct);
        }

        var familyHistory = Added<FamilyRelationshipRequestHistory>().ToLookup(h => h.RequestId);
        foreach (var request in sources.OfType<FamilyRelationshipRequest>())
        foreach (var history in familyHistory[request.Id])
        {
            var type = history.Action switch
            {
                FamilyRelationshipRequestAction.Approved => "Family.RelationshipApproved",
                FamilyRelationshipRequestAction.Rejected => "Family.RelationshipRejected",
                FamilyRelationshipRequestAction.ModificationRequested => "Family.RelationshipChangesRequested",
                _ => null
            };
            if (type is not null)
                await AddNotificationAsync(type, "FamilyRelationship", request.Id, history.Id.ToString("N"), history.Id.ToString("N"),
                    request.RequesterPatientId, null, null, request.SubmittedByApplicationUserId, history.PerformedOnUtc, ct: ct);
        }

        var claimHistory = Added<PatientClaimHistory>().ToLookup(h => h.ClaimRequestId);
        foreach (var claim in sources.OfType<PatientClaimRequest>())
        foreach (var history in claimHistory[claim.Id].Where(h => h.Action is PatientClaimAction.Submitted or PatientClaimAction.Resubmitted or
            PatientClaimAction.ModificationRequested or PatientClaimAction.Rejected or PatientClaimAction.Activated))
            await AddNotificationAsync("Patient.IdentityClaimUpdate", "PatientClaim", claim.Id, history.Id.ToString("N"), history.Id.ToString("N"),
                claim.ApprovedTargetPatientId, null, null, claim.LinkedApplicationUserId, history.OccurredOnUtc, ct: ct);

    }

    private T[] Added<T>() where T : class => ChangeTracker.Entries<T>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToArray();

    internal Task CaptureSubscriptionWhatsAppAsync(string templateCode, DoctorSubscription period, Guid userId,
        string eventKey, Guid? reminderId, WhatsAppSubscriptionData presentation, DateTime now, CancellationToken ct) => NotificationCaptureEnabled
        ? AddNotificationAsync(templateCode, "Subscription", period.Id, eventKey, $"{WhatsAppSourceCapture.SubscriptionRevision(period)}:{reminderId:N}",
            null, period.DoctorId, null, userId, now, ct: ct, whatsAppPresentation: JsonSerializer.Serialize(presentation))
        : Task.CompletedTask;

    internal Task CaptureReceptionWhatsAppAsync(Reception reception, DateTime now, CancellationToken ct) => NotificationCaptureEnabled
        ? AddNotificationAsync("Reception.AccountCreated", "Reception", reception.Id, reception.Id.ToString("N"), "0",
            null, reception.OwnerDoctorId, null, reception.ApplicationUserId, now, ct: ct)
        : Task.CompletedTask;
}

internal sealed class WhatsAppSourceCapture(WaslaDbContext db) : IWhatsAppSourceCapture
{
    public Task SubscriptionAsync(string templateCode, DoctorSubscription period, Guid userId, string eventKey,
        Guid? reminderId, WhatsAppSubscriptionData presentation, DateTime now, CancellationToken ct) =>
        db.CaptureSubscriptionWhatsAppAsync(templateCode, period, userId, eventKey, reminderId, presentation, now, ct);

    public Task ReceptionCreatedAsync(Reception reception, DateTime now, CancellationToken ct) => db.CaptureReceptionWhatsAppAsync(reception, now, ct);

    internal static string SubscriptionRevision(DoctorSubscription period) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        FormattableString.Invariant($"{period.TrialExtensionCount}:{period.StartsAtUtc?.Ticks}:{period.EndsAtUtc?.Ticks}:{period.TermsSnapshotJson}"))));
}

using Wasla.Application.Email;
using Wasla.Domain.Notifications;

namespace Wasla.Application.Features.Notifications;

public enum WhatsAppTemplatePolicy { Restricted, Operational, ClinicalGate }

public static class WhatsAppTemplateCatalog
{
    public static IReadOnlyDictionary<string, WhatsAppTemplatePolicy> Entries { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, WhatsAppTemplatePolicy>(
            new Dictionary<string, WhatsAppTemplatePolicy>(StringComparer.Ordinal)
            {
                [EmailTemplateKeys.PasswordResetOtp] = WhatsAppTemplatePolicy.Restricted,
                [EmailTemplateKeys.PatientEmailVerification] = WhatsAppTemplatePolicy.Restricted,
                [EmailTemplateKeys.PatientAccountActivation] = WhatsAppTemplatePolicy.Restricted,
                [EmailTemplateKeys.DoctorRegistrationReceived] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.DoctorAccountApproved] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.DoctorRegistrationRejected] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.DoctorAccountSuspended] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.DoctorAccountReactivated] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.DoctorSpecializationChangesRequested] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.PatientIdentityClaimUpdate] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.FamilyRelationshipApproved] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.FamilyRelationshipRejected] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.FamilyRelationshipChangesRequested] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.ReceptionAccountCreated] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.ReservationConfirmed] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.ReservationRescheduled] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.ReservationCancelled] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.AppointmentReminder] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.ReservationRestored] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.MedicalUpdateAvailable] = WhatsAppTemplatePolicy.ClinicalGate,
                [EmailTemplateKeys.TrialStarted] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.TrialReminder] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.TrialExpired] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.TrialExtended] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.PaidSubscriptionActivated] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.PaidSubscriptionReminder] = WhatsAppTemplatePolicy.Operational,
                [EmailTemplateKeys.SubscriptionExpired] = WhatsAppTemplatePolicy.Operational
            });

    public static string ForEvent(string eventType, bool reactivated = false) => eventType switch
    {
        "Doctor.Approved" => reactivated ? EmailTemplateKeys.DoctorAccountReactivated : EmailTemplateKeys.DoctorAccountApproved,
        "Doctor.Rejected" => EmailTemplateKeys.DoctorRegistrationRejected,
        "Doctor.Suspended" => EmailTemplateKeys.DoctorAccountSuspended,
        "Reservation.Created" => EmailTemplateKeys.ReservationConfirmed,
        "Appointment.ReminderDue" => EmailTemplateKeys.AppointmentReminder,
        _ when NotificationPolicy.Clinical(eventType) => EmailTemplateKeys.MedicalUpdateAvailable,
        _ => eventType
    };
}

using Wasla.Application.Email;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;

namespace Wasla.Application.Security;

public enum AuthenticationDeliveryPurpose
{
    Registration = 1,
    Claim = 2,
    ProfileEmailVerification = 3,
    PasswordReset = 4,
    ActivationInvitation = 5,
    ActivationVerification = 6,
    ConfirmCredential = 7,
    VerifyNewCredential = 8,
    SecurityNotice = 9,
    RecoveryIntake = 10,
    RecoveryCompletion = 11,
    RecoveryNotice = 12,
    ClaimAccess = 13
}

public interface IAuthenticationMessageDelivery
{
    Task<bool> CanIssueAsync(AuthenticationDeliveryPurpose purpose, VerificationChannel channel, string destination, Guid? accountId, DateTime now, CancellationToken ct);
    Task QueueAsync(AuthenticationDeliveryPurpose purpose, Guid sourceId, VerificationChannel channel, string destination,
        Guid? accountId, string secret, DateTime expires, EmailTemplateModel? email, CancellationToken ct);
}

public static class AuthenticationDestination
{
    public static string? Normalize(VerificationChannel channel, string? destination) => channel switch
    {
        VerificationChannel.Email when PatientIdentityEmail.IsValid(destination) => PatientIdentityEmail.Normalize(destination),
        VerificationChannel.WhatsApp => PhoneNumberPolicy.Normalize(destination)?.National,
        _ => null
    };
}

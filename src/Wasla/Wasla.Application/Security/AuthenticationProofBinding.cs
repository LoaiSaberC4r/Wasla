using System.Text.Json;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;

namespace Wasla.Application.Security;

public static class AuthenticationProofBinding
{
    public static string Account(IPasswordResetProtector protector, ApplicationUser user) =>
        protector.HashResetToken("patient-authentication:account:v1:" + JsonSerializer.Serialize(new
        {
            user.Id, user.IsActive, user.IsFirstLogin, user.PasswordHash, PasswordChanged = user.PasswordChangedOnUtc.Ticks,
            user.Email, EmailVerified = user.EmailVerifiedOnUtc?.Ticks, user.VerifiedMobileNumber,
            MobileVerified = user.MobileVerifiedOnUtc?.Ticks, user.LegacyPatientEmailLogin
        }));

    public static string? ResetDestination(ApplicationUser? user, VerificationChannel channel) => (user, channel) switch
    {
        ({ UserType: not UserType.Patient } nonPatient, VerificationChannel.Email) => nonPatient.Email,
        ({ IsActive: true, EmailVerifiedOnUtc: not null } patient, VerificationChannel.Email) => patient.Email,
        ({ IsActive: true, UserType: UserType.Patient, MobileVerifiedOnUtc: not null } patient, VerificationChannel.WhatsApp) => patient.VerifiedMobileNumber,
        _ => null
    };

    public static bool MatchesReset(IPasswordResetProtector protector, PasswordResetChallenge challenge, ApplicationUser? user) =>
        user is not null && challenge.Destination is { } destination && destination == ResetDestination(user, challenge.Channel) &&
        challenge.CredentialBinding == Account(protector, user);

    public static string ResetOtp(PasswordResetChallenge challenge, string otp) => ResetOtp(challenge.Id,
        challenge.ApplicationUserId, challenge.Channel, challenge.Destination, challenge.CredentialBinding, challenge.CreatedOnUtc, challenge.ExpiresOnUtc, otp);

    public static string ResetOtp(Guid id, Guid accountId, VerificationChannel channel, string? destination,
        string? credentialBinding, DateTime created, DateTime expires, string otp) => FormattableString.Invariant(
        $"password-reset:otp:v2:{id:N}:{accountId:N}:{(int)channel}:{destination}:{credentialBinding}:{created.Ticks}:{expires.Ticks}:{otp}");

    public static string ResetToken(Guid id, string token) => $"password-reset:token:v2:{id:N}:{token}";

    public static string ClaimTarget(IPasswordResetProtector protector, Patient target, Guid? emailOwner) =>
        protector.HashResetToken("patient-identity:approved-target:" + JsonSerializer.Serialize(new
        {
            target.Id, target.NameAr, target.DateOfBirth, target.Gender, Email = PatientIdentityEmail.Normalize(target.Email), EmailOwner = emailOwner
        }));
}

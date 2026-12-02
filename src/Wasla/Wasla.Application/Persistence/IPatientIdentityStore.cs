using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Medications;
using Wasla.Domain.Security;
namespace Wasla.Application.Persistence;

public sealed record PatientMatchCriteria(string? Email, string? PhoneNumber, string? NameAr, DateOnly? DateOfBirth, Gender? Gender = null, bool OnlyUnlinked = false, string? SecondaryPhoneNumber = null);
public interface IPatientIdentityStore
{
    Task<IReadOnlySet<Guid>> PatientsWithContactPhoneAsync(IReadOnlyList<Guid> patients, CancellationToken ct);
    Task LockAsync(CancellationToken ct);
    Task<Wasla.Domain.Security.ApplicationUser?> UserByEmailAsync(string email, CancellationToken ct);
    Task<PatientActivationInvitation?> ActivationResendAsync(string key, CancellationToken ct);
    Task<Patient?> PatientByEmailAsync(string email, CancellationToken ct);
    Task<PatientAccountLink?> LinkByPatientAsync(Guid patient, CancellationToken ct);
    Task<(IReadOnlyList<Patient> Items, long Total)> MatchAsync(PatientMatchCriteria criteria, int page, int size, bool softOr, CancellationToken ct);
    Task<PatientOnboardingChallenge?> ChallengeAsync(Guid id, CancellationToken ct);
    Task<PatientOnboardingChallenge?> MutationReplayAsync(VerificationChannel channel, string destination, string key, CancellationToken ct);
    Task<PatientOnboardingChallenge?> ContinuationAsync(string hash, CancellationToken ct);
    Task<IReadOnlyList<PatientOnboardingChallenge>> RecentChallengesAsync(VerificationChannel channel, string destination, PatientOnboardingPurpose purpose, Guid? userId, Guid? reference, DateTime since, CancellationToken ct);
    Task<PatientClaimRequest?> ClaimAsync(Guid id, CancellationToken ct);
    Task<PatientClaimRequest?> ClaimReplayAsync(VerificationChannel channel, string destination, string key, CancellationToken ct);
    Task<bool> OpenClaimAsync(VerificationChannel channel, string destination, Guid? patient, Guid? excluding, CancellationToken ct);
    Task<(IReadOnlyList<PatientClaimRequest> Items, long Total)> ClaimsAsync(PatientClaimStatus? status, DateTime? from, DateTime? toUtc, string? email, int page, int size, CancellationToken ct);
    Task<IReadOnlyList<PatientClaimEvidence>> EvidenceAsync(Guid claim, CancellationToken ct);
    Task<IReadOnlyList<PatientClaimHistory>> HistoryAsync(Guid claim, CancellationToken ct);
    Task<PatientActivationInvitation?> InvitationAsync(string hash, CancellationToken ct);
    Task<PatientActivationInvitation?> InvitationByIdAsync(Guid id, CancellationToken ct);
    Task<PatientActivationInvitation?> LiveMobileInvitationAsync(string destination, CancellationToken ct);
    Task<PatientCredentialChange?> CredentialChangeAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<PatientCredentialChange>> OpenCredentialChangesAsync(Guid accountId, CancellationToken ct);
    Task<AccountRecoveryRequest?> RecoveryAsync(Guid id, CancellationToken ct);
    Task<AccountRecoveryRequest?> RecoveryReplayAsync(string mobile, string key, CancellationToken ct);
    Task<AccountRecoveryRequest?> ApprovedRecoveryAsync(Guid accountId, CancellationToken ct);
    Task<(IReadOnlyList<AccountRecoveryRequest> Items, long Total)> RecoveriesAsync(AccountRecoveryStatus? status, int page, int size, CancellationToken ct);
    Task<IReadOnlyList<AccountRecoveryEvidence>> RecoveryEvidenceAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<AccountRecoveryHistory>> RecoveryHistoryAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<PatientActivationInvitation>> LiveInvitationsAsync(Guid? claim, Guid? user, CancellationToken ct);
    Task<PatientIdentityAttestation?> AttestationAsync(Guid id, CancellationToken ct);
    Task<bool> HasPracticeRelationshipAsync(Guid patient, Guid practice, CancellationToken ct);
    Task<PatientDuplicateCase?> DuplicateAsync(Guid id, CancellationToken ct);
    Task<PatientDuplicateCase?> OpenDuplicateAsync(Guid lower, Guid higher, CancellationToken ct);
    Task<(IReadOnlyList<PatientDuplicateCase> Items, long Total)> DuplicatesAsync(PatientDuplicateStatus? status, int page, int size, CancellationToken ct);
    Task<MedicationIdempotencyRecord?> OperationAsync(Guid actor, string operation, string key, CancellationToken ct);
}

using Microsoft.EntityFrameworkCore;
using Wasla.Application.Persistence;
using Wasla.Domain.Patients;
using Wasla.Domain.Medications;
using Wasla.Domain.Common;
using Wasla.Domain.Security;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Configurations;
namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class PatientIdentityStore(WaslaDbContext db) : IPatientIdentityStore
{
    internal const string LockResource = "Wasla:PatientIdentity";
    public async Task<IReadOnlySet<Guid>> PatientsWithContactPhoneAsync(IReadOnlyList<Guid> patients, CancellationToken ct) =>
        (await db.PatientContacts.Where(c => patients.Contains(c.PatientId) && c.PhoneNumber != "").Select(c => c.PatientId).Distinct().ToArrayAsync(ct)).ToHashSet();
    public Task<Wasla.Domain.Security.ApplicationUser?> UserByEmailAsync(string email, CancellationToken ct) => db.ApplicationUsers.SingleOrDefaultAsync(u => u.Email == email, ct);
    public Task<PatientActivationInvitation?> ActivationResendAsync(string key, CancellationToken ct) => db.PatientActivationInvitations.SingleOrDefaultAsync(i => i.ResendIdempotencyKey == key, ct);
    public async Task LockAsync(CancellationToken ct)
    {
        if (!db.Database.IsSqlServer()) return;
        // One transaction-owned identity gate establishes a fixed lock order across all identity flows.
        // Booking acquires this only after its existing operational locks; identity writes never acquire booking locks.
        await db.Database.ExecuteSqlInterpolatedAsync($"DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource={LockResource}, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000; IF @r < 0 THROW 51005, 'Identity operation busy.', 1;", ct);
    }
    public Task<Patient?> PatientByEmailAsync(string email, CancellationToken ct) => db.Patients.SingleOrDefaultAsync(p => p.Email != null && EF.Property<string>(p, "NormalizedEmail") == email, ct);
    public Task<PatientAccountLink?> LinkByPatientAsync(Guid patient, CancellationToken ct) => db.PatientAccountLinks.SingleOrDefaultAsync(l => l.PatientId == patient, ct);
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1311", Justification = "ToUpper is translated to database UPPER, not evaluated under the CLR culture.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1304", Justification = "The provider translates UPPER; culture overloads cannot be translated.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1862", Justification = "StringComparison overloads cannot be translated by EF Core SQL Server.")]
    public async Task<(IReadOnlyList<Patient> Items, long Total)> MatchAsync(PatientMatchCriteria c, int page, int size, bool softOr, CancellationToken ct)
    {
        var q = db.Patients.AsQueryable();
        if (c.OnlyUnlinked) q = q.Where(p => !db.PatientAccountLinks.Any(l => l.PatientId == p.Id));
        var email = PatientIdentityEmail.Normalize(c.Email); var phone = c.PhoneNumber?.Trim(); var secondary = c.SecondaryPhoneNumber?.Trim(); var name = c.NameAr?.Trim().ToUpperInvariant();
        var primaryForms = PhoneNumberPolicy.EgyptianRepresentations(phone);
        var secondaryForms = PhoneNumberPolicy.EgyptianRepresentations(secondary);
        var softForms = primaryForms.Concat(secondaryForms).Distinct(StringComparer.Ordinal).ToArray();
        if (email is not null && !softOr) q = q.Where(p => p.Email != null && EF.Property<string>(p, "NormalizedEmail") == email);
        else if (softOr) q = q.Where(p => email != null && p.Email != null && EF.Property<string>(p, "NormalizedEmail") == email ||
            softForms.Contains(EF.Property<string>(p, PhoneSearchColumn.Name)) || db.PatientContacts.Any(c => c.PatientId == p.Id &&
                softForms.Contains(EF.Property<string>(c, PhoneSearchColumn.Name))) ||
            phone != null && phone != "" && (p.PhoneNumber == phone || db.PatientContacts.Any(c => c.PatientId == p.Id && c.PhoneNumber == phone)) ||
            secondary != null && secondary != "" && (p.PhoneNumber == secondary || db.PatientContacts.Any(c => c.PatientId == p.Id && c.PhoneNumber == secondary)) || name != null && name != "" && EF.Property<string>(p, "NormalizedSearchNameAr") == name &&
            p.DateOfBirth == c.DateOfBirth && (!c.Gender.HasValue || p.Gender == c.Gender));
        else
        {
            if (!string.IsNullOrEmpty(phone)) q = q.Where(p => p.PhoneNumber == phone || primaryForms.Contains(EF.Property<string>(p, PhoneSearchColumn.Name)) ||
                db.PatientContacts.Any(c => c.PatientId == p.Id && (c.PhoneNumber == phone || primaryForms.Contains(EF.Property<string>(c, PhoneSearchColumn.Name)))));
            if (!string.IsNullOrEmpty(name)) q = q.Where(p => EF.Property<string>(p, "NormalizedSearchNameAr").StartsWith(name) || p.NameEn != null && EF.Property<string>(p, "NormalizedSearchNameEn").StartsWith(name));
            if (c.DateOfBirth.HasValue) q = q.Where(p => p.DateOfBirth == c.DateOfBirth);
            if (c.Gender.HasValue) q = q.Where(p => p.Gender == c.Gender);
        }
        var total = await q.LongCountAsync(ct);
        return (await q.OrderBy(p => p.NameAr).ThenBy(p => p.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct), total);
    }
    public Task<PatientOnboardingChallenge?> ChallengeAsync(Guid id, CancellationToken ct) => db.PatientOnboardingChallenges.SingleOrDefaultAsync(x => x.Id == id, ct);
    public Task<PatientOnboardingChallenge?> MutationReplayAsync(VerificationChannel channel, string destination, string key, CancellationToken ct) =>
        db.PatientOnboardingChallenges.Where(c => c.Channel == channel && c.NormalizedEmail == destination && c.MutationIdempotencyKey == key && c.MutationResponseJson != null).OrderByDescending(c => c.CreatedOnUtc).FirstOrDefaultAsync(ct);
    public Task<PatientOnboardingChallenge?> ContinuationAsync(string hash, CancellationToken ct) => db.PatientOnboardingChallenges.SingleOrDefaultAsync(x => x.ContinuationTokenHash == hash, ct);
    public async Task<IReadOnlyList<PatientOnboardingChallenge>> RecentChallengesAsync(VerificationChannel channel, string destination,
        PatientOnboardingPurpose purpose, Guid? userId, Guid? reference, DateTime since, CancellationToken ct) =>
        await db.PatientOnboardingChallenges.Where(x => x.Channel == channel && x.NormalizedEmail == destination && x.Purpose == purpose &&
            x.ApplicationUserId == userId && x.PatientReference == reference && x.CreatedOnUtc >= since).OrderByDescending(x => x.CreatedOnUtc).Take(20).ToArrayAsync(ct);
    public Task<PatientClaimRequest?> ClaimAsync(Guid id, CancellationToken ct) => db.PatientClaimRequests.SingleOrDefaultAsync(x => x.Id == id, ct);
    public Task<PatientClaimRequest?> ClaimReplayAsync(VerificationChannel channel, string destination, string key, CancellationToken ct) =>
        db.PatientClaimRequests.SingleOrDefaultAsync(x => x.ClaimantChannel == channel && x.ClaimantNormalizedEmail == destination && x.IdempotencyKey == key, ct);
    public Task<bool> OpenClaimAsync(VerificationChannel channel, string destination, Guid? patient, Guid? excluding, CancellationToken ct) => db.PatientClaimRequests.AnyAsync(x => x.Id != excluding &&
        (patient != null && x.TargetPatientId == patient || x.ClaimantChannel == channel && x.ClaimantNormalizedEmail == destination &&
            (patient == null && x.TargetPatientId == null || x.Status == PatientClaimStatus.ApprovedPendingActivation)) &&
        (x.Status == PatientClaimStatus.PendingReview || x.Status == PatientClaimStatus.ModificationRequested || x.Status == PatientClaimStatus.ApprovedPendingActivation), ct);
    public async Task<(IReadOnlyList<PatientClaimRequest> Items, long Total)> ClaimsAsync(PatientClaimStatus? status, DateTime? from, DateTime? toUtc, string? email, int page, int size, CancellationToken ct)
    {
        var q = db.PatientClaimRequests.Where(x => (!status.HasValue || x.Status == status) && (!from.HasValue || x.SubmittedOnUtc >= from) &&
            (!toUtc.HasValue || x.SubmittedOnUtc <= toUtc) && (email == null || x.ClaimantChannel == VerificationChannel.Email && x.ClaimantNormalizedEmail == email));
        return (await q.OrderByDescending(x => x.SubmittedOnUtc).ThenBy(x => x.Id).Skip((page - 1) * size).Take(size).ToArrayAsync(ct), await q.LongCountAsync(ct));
    }
    public async Task<IReadOnlyList<PatientClaimEvidence>> EvidenceAsync(Guid claim, CancellationToken ct) => await db.PatientClaimEvidences.Where(x => x.ClaimRequestId == claim).OrderBy(x => x.RevisionNumber).ThenBy(x => x.Id).ToArrayAsync(ct);
    public async Task<IReadOnlyList<PatientClaimHistory>> HistoryAsync(Guid claim, CancellationToken ct) => await db.PatientClaimHistories.Where(x => x.ClaimRequestId == claim).OrderBy(x => x.OccurredOnUtc).ThenBy(x => x.Id).ToArrayAsync(ct);
    public Task<PatientActivationInvitation?> InvitationAsync(string hash, CancellationToken ct) => db.PatientActivationInvitations.SingleOrDefaultAsync(x => x.TokenHash == hash, ct);
    public Task<PatientActivationInvitation?> InvitationByIdAsync(Guid id, CancellationToken ct) => db.PatientActivationInvitations.SingleOrDefaultAsync(x => x.Id == id, ct);
    public Task<PatientActivationInvitation?> LiveMobileInvitationAsync(string destination, CancellationToken ct) =>
        db.PatientActivationInvitations.SingleOrDefaultAsync(x => x.Channel == VerificationChannel.WhatsApp && x.NormalizedEmail == destination &&
            x.ConsumedOnUtc == null && x.RevokedOnUtc == null, ct);
    public Task<PatientCredentialChange?> CredentialChangeAsync(Guid id, CancellationToken ct) =>
        db.Set<PatientCredentialChange>().SingleOrDefaultAsync(change => change.Id == id, ct);
    public async Task<IReadOnlyList<PatientCredentialChange>> OpenCredentialChangesAsync(Guid accountId, CancellationToken ct) =>
        await db.Set<PatientCredentialChange>().Where(change => change.AccountId == accountId &&
            change.Stage != PatientCredentialChangeStage.Completed && change.Stage != PatientCredentialChangeStage.Cancelled).ToArrayAsync(ct);
    public Task<AccountRecoveryRequest?> RecoveryAsync(Guid id, CancellationToken ct) =>
        db.Set<AccountRecoveryRequest>().SingleOrDefaultAsync(r => r.Id == id, ct);
    public Task<AccountRecoveryRequest?> RecoveryReplayAsync(string mobile, string key, CancellationToken ct) =>
        db.Set<AccountRecoveryRequest>().SingleOrDefaultAsync(r => r.ReplacementMobile == mobile && r.SubmissionKey == key, ct);
    public Task<AccountRecoveryRequest?> ApprovedRecoveryAsync(Guid accountId, CancellationToken ct) =>
        db.Set<AccountRecoveryRequest>().SingleOrDefaultAsync(r => r.AccountId == accountId && r.Status == AccountRecoveryStatus.ApprovedPendingVerification, ct);
    public async Task<(IReadOnlyList<AccountRecoveryRequest> Items, long Total)> RecoveriesAsync(AccountRecoveryStatus? status, int page, int size, CancellationToken ct)
    {
        var query = db.Set<AccountRecoveryRequest>().AsNoTracking().Where(r => status == null || r.Status == status);
        var count = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(r => r.CreatedOnUtc).ThenBy(r => r.Id).Skip((page - 1) * size).Take(size).ToArrayAsync(ct);
        return (items, count);
    }
    public async Task<IReadOnlyList<AccountRecoveryEvidence>> RecoveryEvidenceAsync(Guid id, CancellationToken ct) =>
        await db.Set<AccountRecoveryEvidence>().AsNoTracking().Where(e => e.RequestId == id).OrderBy(e => e.Revision).ThenBy(e => e.Type).ToArrayAsync(ct);
    public async Task<IReadOnlyList<AccountRecoveryHistory>> RecoveryHistoryAsync(Guid id, CancellationToken ct) =>
        await db.Set<AccountRecoveryHistory>().AsNoTracking().Where(e => e.RequestId == id).OrderBy(e => e.OccurredOnUtc).ThenBy(e => e.Id).ToArrayAsync(ct);
    public async Task<IReadOnlyList<PatientActivationInvitation>> LiveInvitationsAsync(Guid? claim, Guid? user, CancellationToken ct) => await db.PatientActivationInvitations.Where(x =>
        (claim != null && x.ClaimRequestId == claim || user != null && x.ApplicationUserId == user) && x.ConsumedOnUtc == null && x.RevokedOnUtc == null).ToArrayAsync(ct);
    public Task<PatientIdentityAttestation?> AttestationAsync(Guid id, CancellationToken ct) => db.PatientIdentityAttestations.SingleOrDefaultAsync(x => x.Id == id, ct);
    public async Task<bool> HasPracticeRelationshipAsync(Guid patient, Guid practice, CancellationToken ct) =>
        await db.Reservations.AnyAsync(x => x.PatientId == patient && x.DoctorPracticeId == practice, ct) ||
        await db.Set<Wasla.Domain.Tickets.Ticket>().AnyAsync(x => x.PatientId == patient && x.DoctorPracticeId == practice, ct);
    public Task<PatientDuplicateCase?> DuplicateAsync(Guid id, CancellationToken ct) => db.PatientDuplicateCases.SingleOrDefaultAsync(x => x.Id == id, ct);
    public Task<PatientDuplicateCase?> OpenDuplicateAsync(Guid lower, Guid higher, CancellationToken ct) => db.PatientDuplicateCases.SingleOrDefaultAsync(x => x.LowerPatientId == lower && x.HigherPatientId == higher && x.Status == PatientDuplicateStatus.NeedsMoreEvidence, ct);
    public async Task<(IReadOnlyList<PatientDuplicateCase> Items, long Total)> DuplicatesAsync(PatientDuplicateStatus? status, int page, int size, CancellationToken ct)
    {
        var q = db.PatientDuplicateCases.Where(x => !status.HasValue || x.Status == status);
        return (await q.OrderByDescending(x => x.CreatedOnUtc).ThenBy(x => x.Id).Skip((page - 1) * size).Take(size).ToArrayAsync(ct), await q.LongCountAsync(ct));
    }
    public Task<MedicationIdempotencyRecord?> OperationAsync(Guid actor, string operation, string key, CancellationToken ct) => db.Set<MedicationIdempotencyRecord>().SingleOrDefaultAsync(x => x.ActorApplicationUserId == actor && x.Operation == operation && x.IdempotencyKey == key, ct);
}

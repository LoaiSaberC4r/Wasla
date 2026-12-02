using System.Text.Json;
using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Encryption;
using BuildingBlock.Application.Abstraction.Media;
using BuildingBlock.Application.Abstraction.Persistence;
using BuildingBlock.Application.Abstraction.Security;
using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using Microsoft.Extensions.Options;
using Wasla.Application.Features.Auth;
using Wasla.Application.Media;
using Wasla.Application.Persistence;
using Wasla.Application.Security;
using Wasla.Domain.Archives;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;

namespace Wasla.Application.Features.PatientOnboarding;

public enum RecoveryAction { Start, Submit, Resubmit, StartCompletion, Complete, Cancel, Approve, Reject, RequestModification }
public enum RecoveryRead { Track, List, Details, Evidence, History }

public sealed record AccountRecoveryCommand(RecoveryAction Action, Guid Id = default, string? Token = null, string? IdempotencyKey = null,
    string? Destination = null, AccountRecoveryApplicant? Applicant = null, string? RowVersion = null,
    string? VerificationToken = null, string? Password = null, string? ConfirmPassword = null,
    Guid? ReviewedTargetPatientId = null, string? Reason = null, Guid[]? ReviewedEvidenceIds = null)
    : ICommand<object>, ITransactionalCommand<WaslaWritePersistence>;

public sealed record AccountRecoveryQuery(RecoveryRead Action, Guid Id = default, string? Token = null, Guid? EvidenceId = null,
    AccountRecoveryStatus? Status = null, int PageNumber = 1, int PageSize = 20) : IQuery<object>;

public sealed record AccountRecoveryApplicant(string Identifier, AuthenticationIdentifierType IdentifierType, string ApplicantName,
    DateOnly DateOfBirth, Gender Gender, MediaUpload? IdentityFront, MediaUpload? IdentityBack, MediaUpload? BirthCertificate);

public sealed record AccountRecoverySubmitted(Guid RequestId, AccountRecoveryStatus Status, string TrackingToken);
public sealed record AccountRecoveryView(Guid RequestId, AccountRecoveryStatus Status, int EvidenceRevision, DateTime CreatedOnUtc,
    DateTime LastActivityOnUtc, DateTime ExpiresOnUtc, string RowVersion, bool RequiresLogin);

internal sealed class AccountRecoveryWorkflow(IPatientIdentityStore store, IWaslaDataStore data, ICurrentUser current,
    IDateTimeProvider clock, PatientIdentityWorkflow onboarding, IPasswordResetProtector protector, IPasswordService passwords,
    IOptionsMonitor<PatientAuthenticationOptions> options, IAuthenticationMessageDelivery delivery, IMediaService media,
    IPrivateMediaReader privateMedia, IPatientIdentityMediaCompensation compensation)
    : ICommandHandler<AccountRecoveryCommand, object>, IQueryHandler<AccountRecoveryQuery, object>
{
    private DateTime Now => clock.UtcNow;
    private static Error Invalid => Error.Validation("AccountRecovery.Invalid", "The recovery request is incomplete or invalid.");
    private static Error StateConflict => Error.Conflict("AccountRecovery.InvalidState", "The recovery request cannot proceed in its current state.");
    private static Error NotFound => Error.NotFound("AccountRecovery.NotFound", "The recovery request was not found.");
    private static Error Denied => Error.Security("AccountRecovery.AccessDenied", "You do not have access to account recovery review.");

    public async Task<Result<object>> Handle(AccountRecoveryCommand command, CancellationToken ct)
    {
        if (!Enum.IsDefined(command.Action)) return Fail(Invalid);
        await store.LockAsync(ct);
        if (command.Action == RecoveryAction.Start)
        {
            var mobile = PhoneNumberPolicy.Normalize(command.Destination)?.National;
            if (mobile is null) return Fail(Invalid);
            var issued = await onboarding.IssueOnboardingOtpAsync(PatientOnboardingPurpose.RecoveryIntake, AuthenticationDeliveryPurpose.RecoveryIntake,
                VerificationChannel.WhatsApp, mobile, null, null, ct);
            if (issued.IsSuccess) await data.SaveChangesAsync(ct);
            return issued;
        }
        if (command.Action == RecoveryAction.Submit) return await SubmitAsync(command, ct);

        var permission = command.Action switch
        {
            RecoveryAction.Approve => PermissionNames.AccountRecoveryApprove,
            RecoveryAction.Reject => PermissionNames.AccountRecoveryReject,
            RecoveryAction.RequestModification => PermissionNames.AccountRecoveryRequestModification,
            _ => null
        };
        if (permission is not null && !await CanReviewAsync(permission, ct)) return Fail(Denied);
        var recovery = await store.RecoveryAsync(command.Id, ct);
        if (recovery is null || permission is null && !AccountRecoveryProof.CanTrack(protector, recovery, command.Token)) return Fail(NotFound);
        if (command.Action == RecoveryAction.StartCompletion) return await StartCompletionAsync(recovery, ct);
        if (command.Action == RecoveryAction.Complete) return await CompleteAsync(command, recovery, ct);
        if (command.Action == RecoveryAction.Resubmit) return await ResubmitAsync(command, recovery, ct);
        if (command.Action == RecoveryAction.Cancel)
        {
            if (!recovery.IsOpen(Now)) return Fail(StateConflict);
            var from = recovery.Status;
            recovery.Close(Now, cancel: true);
            History(recovery, from);
            await data.SaveChangesAsync(ct);
            return Ok(View(recovery));
        }
        return await ReviewAsync(command, recovery, ct);
    }

    public async Task<Result<object>> Handle(AccountRecoveryQuery query, CancellationToken ct)
    {
        var permission = query.Action switch
        {
            RecoveryRead.List => PermissionNames.AccountRecoveryViewAll,
            RecoveryRead.Details => PermissionNames.AccountRecoveryViewDetails,
            RecoveryRead.Evidence => PermissionNames.AccountRecoveryViewEvidence,
            RecoveryRead.History => PermissionNames.AccountRecoveryViewHistory,
            _ => null
        };
        if (permission is not null && !await CanReviewAsync(permission, ct)) return Fail(Denied);
        if (query.Action == RecoveryRead.List)
        {
            if (query.PageNumber is < 1 or > 100000 || query.PageSize is < 1 or > 100 ||
                query.Status is { } status && !Enum.IsDefined(status)) return Fail(Invalid);
            var page = await store.RecoveriesAsync(query.Status, query.PageNumber, query.PageSize, ct);
            return Ok(new { Items = page.Items.Select(View), TotalCount = page.Total, query.PageNumber, query.PageSize });
        }
        var recovery = await store.RecoveryAsync(query.Id, ct);
        if (recovery is null) return Fail(NotFound);
        if (query.Action == RecoveryRead.Track)
            return AccountRecoveryProof.CanTrack(protector, recovery, query.Token) ? Ok(View(recovery)) : Fail(NotFound);
        if (query.Action == RecoveryRead.History)
            return Ok(new { Items = (await store.RecoveryHistoryAsync(recovery.Id, ct)).Select(h => new
            {
                h.Id, h.Revision, h.From, h.To, h.ActorId, h.OccurredOnUtc, h.Reason,
                ReviewedEvidenceIds = h.ReviewedEvidence is null ? Array.Empty<Guid>() : JsonSerializer.Deserialize<Guid[]>(h.ReviewedEvidence)
            }) });

        var evidence = await store.RecoveryEvidenceAsync(recovery.Id, ct);
        if (query.Action == RecoveryRead.Evidence)
        {
            var item = evidence.SingleOrDefault(e => e.Id == query.EvidenceId);
            if (item is null) return Fail(NotFound);
            var file = await privateMedia.OpenAsync(item.PrivateMediaKey, ct);
            if (file is null) return Fail(NotFound);
            data.Add(new ArchiveAuditEvent("AccountRecoveryEvidenceRead", "AccountRecoveryEvidence", item.Id, null, current.UserId, Now));
            await data.SaveChangesAsync(ct);
            return Ok(file with { FileName = "identity-evidence" + Path.GetExtension(file.FileName) });
        }
        if (query.Action != RecoveryRead.Details) return Fail(Invalid);
        return Ok(new { Request = View(recovery), recovery.PatientId, recovery.AccountId, recovery.ApplicantName,
            recovery.ApplicantDateOfBirth, recovery.ApplicantGender, ReplacementMobileMasked = PatientIdentityEmail.MaskPhone(recovery.ReplacementMobile),
            Evidence = evidence.Select(e => new { e.Id, e.Revision, e.Type, e.UploadedOnUtc }) });
    }

    private async Task<Result<object>> SubmitAsync(AccountRecoveryCommand command, CancellationToken ct)
    {
        if (!ValidApplicant(command.Applicant, Now) || !Guid.TryParse(command.IdempotencyKey, out _)) return Fail(Invalid);
        var proof = await onboarding.ProofAsync(command.Token, PatientOnboardingAction.RecoverAccount, false, ct);
        if (proof is null || proof.Channel != VerificationChannel.WhatsApp || proof.Purpose != PatientOnboardingPurpose.RecoveryIntake) return Fail(NotFound);
        var applicant = command.Applicant!;
        var fingerprint = await ApplicantFingerprintAsync(applicant, ct);
        var replay = await store.RecoveryReplayAsync(proof.NormalizedEmail, command.IdempotencyKey!, ct);
        if (replay is not null)
            return replay.SourceChallengeId == proof.Id && replay.SubmissionFingerprint == fingerprint
                ? Ok(new AccountRecoverySubmitted(replay.Id, AccountRecoveryStatus.PendingReview,
                    AccountRecoveryProof.TrackingToken(protector, replay.Id, command.Token!)))
                : Fail(PatientIdentityErrors.Conflict("PatientIdentity.IdempotencyKeyReused"));
        if (proof.ConsumedOnUtc is not null) return Fail(NotFound);
        var id = Guid.NewGuid();
        var token = AccountRecoveryProof.TrackingToken(protector, id, command.Token!);
        var now = Now;
        var recovery = new AccountRecoveryRequest(id, proof.Id, proof.NormalizedEmail,
            protector.HashResetToken(AccountRecoveryProof.TrackingScope(id, token)), command.IdempotencyKey!, fingerprint,
            applicant.ApplicantName.Trim(), applicant.DateOfBirth, applicant.Gender, now, now.AddDays(options.CurrentValue.RecoveryReviewLifetimeDays));
        data.Add(recovery);
        await ResolveTargetAsync(recovery, applicant, ct);
        await SaveEvidenceAsync(recovery, applicant, ct);
        if (!onboarding.ConsumeProof(proof, PatientOnboardingAction.RecoverAccount, fingerprint)) return Fail(NotFound);
        History(recovery, null);
        await data.SaveChangesAsync(ct);
        return Ok(new AccountRecoverySubmitted(id, AccountRecoveryStatus.PendingReview, token));
    }

    private async Task<Result<object>> ResubmitAsync(AccountRecoveryCommand command, AccountRecoveryRequest recovery, CancellationToken ct)
    {
        if (!ValidApplicant(command.Applicant, Now) || !Guid.TryParse(command.IdempotencyKey, out _)) return Fail(Invalid);
        var applicant = command.Applicant!;
        var fingerprint = await ApplicantFingerprintAsync(applicant, ct);
        if (recovery.ResubmissionKey == command.IdempotencyKey)
            return recovery.ResubmissionFingerprint == fingerprint ? Ok(View(recovery)) : Fail(PatientIdentityErrors.Conflict("PatientIdentity.IdempotencyKeyReused"));
        if (!recovery.IsOpen(Now) || recovery.Status != AccountRecoveryStatus.ModificationRequested) return Fail(StateConflict);
        if (!VersionMatches(recovery, command.RowVersion)) return Fail(Concurrency());
        recovery.Resubmit(command.IdempotencyKey!, fingerprint, applicant.ApplicantName.Trim(), applicant.DateOfBirth, applicant.Gender, Now);
        await ResolveTargetAsync(recovery, applicant, ct);
        await SaveEvidenceAsync(recovery, applicant, ct);
        History(recovery, AccountRecoveryStatus.ModificationRequested);
        await data.SaveChangesAsync(ct);
        return Ok(View(recovery));
    }

    private async Task<Result<object>> ReviewAsync(AccountRecoveryCommand command, AccountRecoveryRequest recovery, CancellationToken ct)
    {
        if (!recovery.IsOpen(Now) || recovery.Status != AccountRecoveryStatus.PendingReview) return Fail(StateConflict);
        if (!VersionMatches(recovery, command.RowVersion)) return Fail(Concurrency());
        if (command.Reason is not { Length: > 0 and <= 1000 } reason || string.IsNullOrWhiteSpace(reason)) return Fail(Invalid);
        var reviewed = command.ReviewedEvidenceIds ?? [];
        var evidence = await store.RecoveryEvidenceAsync(recovery.Id, ct);
        if (reviewed.Length > 4 || reviewed.Distinct().Count() != reviewed.Length ||
            reviewed.Any(id => !evidence.Any(e => e.Id == id && e.Revision == recovery.EvidenceRevision))) return Fail(Invalid);
        var decision = command.Action switch
        {
            RecoveryAction.Approve => AccountRecoveryStatus.ApprovedPendingVerification,
            RecoveryAction.Reject => AccountRecoveryStatus.Rejected,
            _ => AccountRecoveryStatus.ModificationRequested
        };
        DateTime? expires = null;
        if (decision == AccountRecoveryStatus.ApprovedPendingVerification)
        {
            if (command.ReviewedTargetPatientId is null || command.ReviewedTargetPatientId != recovery.PatientId ||
                !evidence.Any(e => e.Type == PatientClaimEvidenceType.GovernmentIdFront && reviewed.Contains(e.Id))) return Fail(Invalid);
            var user = await CurrentTargetAsync(recovery, ct);
            if (user is null || await data.FindPatientUserByVerifiedMobileAsync(recovery.ReplacementMobile, ct) is not null) return Fail(StateConflict);
            var previous = await store.ApprovedRecoveryAsync(user.Id, ct);
            if (previous is not null)
            {
                if (previous.IsOpen(Now)) return Fail(StateConflict);
                previous.Close(Now, cancel: false);
                History(previous, AccountRecoveryStatus.ApprovedPendingVerification);
                await data.SaveChangesAsync(ct);
            }
            expires = Now.AddHours(options.CurrentValue.RecoveryCompletionLifetimeHours);
        }
        recovery.Review(decision, current.UserId!.Value, reason, Now, expires);
        History(recovery, AccountRecoveryStatus.PendingReview, current.UserId, reason, reviewed);
        await data.SaveChangesAsync(ct);
        return Ok(View(recovery));
    }

    private async Task<Result<object>> StartCompletionAsync(AccountRecoveryRequest recovery, CancellationToken ct)
    {
        if (!recovery.IsOpen(Now) || recovery.Status != AccountRecoveryStatus.ApprovedPendingVerification || await CurrentTargetAsync(recovery, ct) is null)
            return Fail(StateConflict);
        var issued = await onboarding.IssueOnboardingOtpAsync(PatientOnboardingPurpose.RecoveryCompletion, AuthenticationDeliveryPurpose.RecoveryCompletion,
            VerificationChannel.WhatsApp, recovery.ReplacementMobile, recovery.AccountId, recovery.Id, ct);
        if (issued.IsSuccess) await data.SaveChangesAsync(ct);
        return issued;
    }

    private async Task<Result<object>> CompleteAsync(AccountRecoveryCommand command, AccountRecoveryRequest recovery, CancellationToken ct)
    {
        if (command.Password is not { Length: > 0 and <= 1000 } password || password != command.ConfirmPassword ||
            !passwords.IsStrongPassword(password) || !Guid.TryParse(command.IdempotencyKey, out _)) return Fail(Invalid);
        var fingerprint = protector.HashResetToken($"account-recovery:completion:{recovery.Id:N}:{command.VerificationToken}:{password}");
        if (recovery.Status == AccountRecoveryStatus.Completed)
            return recovery.CompletionKey == command.IdempotencyKey && recovery.CompletionFingerprint == fingerprint
                ? Ok(View(recovery)) : Fail(StateConflict);
        if (!recovery.IsOpen(Now) || recovery.Status != AccountRecoveryStatus.ApprovedPendingVerification) return Fail(StateConflict);
        var proof = await onboarding.ProofAsync(command.VerificationToken, PatientOnboardingAction.CompleteRecovery, true, ct);
        if (proof is null || proof.Channel != VerificationChannel.WhatsApp || proof.PatientReference != recovery.Id ||
            proof.ApplicationUserId != recovery.AccountId || proof.NormalizedEmail != recovery.ReplacementMobile) return Fail(NotFound);
        var user = await CurrentTargetAsync(recovery, ct);
        if (user is null || await data.FindPatientUserByVerifiedMobileAsync(recovery.ReplacementMobile, ct) is not null) return Fail(StateConflict);
        if (await passwords.VerifyAsync(password, user.PasswordHash, ct)) return Fail(AuthErrors.PasswordMustBeDifferent);
        var oldEmail = user.Email;
        var oldVerifiedEmail = user.EmailVerifiedOnUtc is not null ? oldEmail : null;
        var oldMobile = user.VerifiedMobileNumber;
        var hash = await passwords.HashAsync(password, ct);
        var now = Now;
        if (!recovery.IsOpen(now) || !onboarding.ConsumeProof(proof, PatientOnboardingAction.CompleteRecovery, fingerprint)) return Fail(StateConflict);
        var applied = user.ApplyPatientAccountRecovery(recovery.ReplacementMobile, hash, now);
        if (applied.IsFailure) return Result<object>.Fail(applied.Errors);
        recovery.Complete(command.IdempotencyKey!, fingerprint, oldEmail, now);
        foreach (var challenge in await data.ListActiveChallengesAsync(user.Id, ct)) _ = challenge.Invalidate(now);
        foreach (var operation in await store.OpenCredentialChangesAsync(user.Id, ct)) operation.Cancel();
        History(recovery, AccountRecoveryStatus.ApprovedPendingVerification);
        data.Add(new ArchiveAuditEvent("PatientAccountRecovered", "ApplicationUser", user.Id, null, user.Id, now));
        if (oldVerifiedEmail is not null)
            await delivery.QueueAsync(AuthenticationDeliveryPurpose.RecoveryNotice, recovery.Id, VerificationChannel.Email, oldVerifiedEmail, user.Id, "", now.AddHours(1), null, ct);
        if (oldMobile is not null && options.CurrentValue.WhatsAppDeliveryEnabled)
            await delivery.QueueAsync(AuthenticationDeliveryPurpose.RecoveryNotice, recovery.Id, VerificationChannel.WhatsApp, oldMobile, user.Id, "", now.AddHours(1), null, ct);
        await data.SaveChangesAsync(ct);
        return Ok(View(recovery));
    }

    private async Task ResolveTargetAsync(AccountRecoveryRequest recovery, AccountRecoveryApplicant applicant, CancellationToken ct)
    {
        var identifier = applicant.Identifier.Trim();
        var user = applicant.IdentifierType switch
        {
            AuthenticationIdentifierType.Username when identifier.Length <= 100 => await data.FindUserByUserNameAsync(identifier, ct),
            AuthenticationIdentifierType.Email when AuthenticationDestination.Normalize(VerificationChannel.Email, identifier) is { } email => await data.FindUserByEmailAsync(email, ct),
            AuthenticationIdentifierType.Mobile when PhoneNumberPolicy.Normalize(identifier) is { } phone => await data.FindPatientUserByVerifiedMobileAsync(phone.National, ct),
            _ => null
        };
        if (user is not { IsActive: true, IsFirstLogin: false, UserType: UserType.Patient }) return;
        var link = await data.FindPatientAccountLinkAsync(user.Id, ct);
        var patient = link is null ? null : await data.FindPatientByIdAsync(link.PatientId, ct);
        if (patient is null || link is null || !DemographicsMatch(recovery, patient, Now)) return;
        recovery.BindTarget(user.Id, patient.Id, link.Id, AuthenticationProofBinding.Account(protector, user));
    }

    private async Task<ApplicationUser?> CurrentTargetAsync(AccountRecoveryRequest recovery, CancellationToken ct)
    {
        if (recovery.AccountId is not { } id) return null;
        var user = await data.FindUserByIdAsync(id, ct);
        if (user is not { IsActive: true, IsFirstLogin: false, UserType: UserType.Patient } ||
            recovery.AccountBinding != AuthenticationProofBinding.Account(protector, user)) return null;
        var link = await data.FindPatientAccountLinkAsync(id, ct);
        if (link is null || link.Id != recovery.AccountLinkId || link.PatientId != recovery.PatientId) return null;
        var patient = await data.FindPatientByIdAsync(link.PatientId, ct);
        return patient is not null && DemographicsMatch(recovery, patient, Now) ? user : null;
    }

    private static bool ValidApplicant(AccountRecoveryApplicant? applicant, DateTime now) => applicant is
        { Identifier.Length: > 0 and <= 200, ApplicantName.Length: > 0 and <= 200, IdentityFront: not null } &&
        !string.IsNullOrWhiteSpace(applicant.Identifier) && !string.IsNullOrWhiteSpace(applicant.ApplicantName) &&
        applicant.DateOfBirth != default && DateOnly.FromDateTime(now).AddYears(-16) >= applicant.DateOfBirth &&
        Enum.IsDefined(applicant.IdentifierType) && applicant.Gender is Gender.Male or Gender.Female;

    private static bool DemographicsMatch(AccountRecoveryRequest recovery, Patient patient, DateTime now) =>
        patient.DateOfBirth == recovery.ApplicantDateOfBirth && patient.Gender == recovery.ApplicantGender &&
        DateOnly.FromDateTime(now).AddYears(-16) >= patient.DateOfBirth &&
        (string.Equals(patient.NameAr, recovery.ApplicantName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(patient.NameEn, recovery.ApplicantName, StringComparison.OrdinalIgnoreCase));

    private static (MediaUpload? Upload, PatientClaimEvidenceType Type)[] Uploads(AccountRecoveryApplicant applicant) =>
        [(applicant.IdentityFront, PatientClaimEvidenceType.GovernmentIdFront), (applicant.IdentityBack, PatientClaimEvidenceType.GovernmentIdBack),
            (applicant.BirthCertificate, PatientClaimEvidenceType.BirthCertificate)];

    private async Task<string> ApplicantFingerprintAsync(AccountRecoveryApplicant applicant, CancellationToken ct)
    {
        var hashes = new List<string>();
        foreach (var (upload, type) in Uploads(applicant))
            if (upload is not null) hashes.Add($"{type}:{await PatientIdentityUploadFingerprint.HashAsync(upload, ct)}");
        return protector.HashResetToken("account-recovery:applicant:v1:" + JsonSerializer.Serialize(new
        { applicant.Identifier, applicant.IdentifierType, applicant.ApplicantName, applicant.DateOfBirth, applicant.Gender, hashes }));
    }

    private async Task SaveEvidenceAsync(AccountRecoveryRequest recovery, AccountRecoveryApplicant applicant, CancellationToken ct)
    {
        foreach (var (upload, type) in Uploads(applicant))
        {
            if (upload is null) continue;
            var hash = await PatientIdentityUploadFingerprint.HashAsync(upload, ct);
            var saved = await media.SaveAsync(upload, new MediaStorageRequest($"AccountRecovery/{recovery.Id:N}/{recovery.EvidenceRevision}"), ct);
            compensation.Track(saved.Key);
            data.Add(new AccountRecoveryEvidence(Guid.NewGuid(), recovery.Id, recovery.EvidenceRevision, type, saved.Key, saved.ContentType, saved.Length, hash!, Now));
        }
    }

    private async Task<bool> CanReviewAsync(string permission, CancellationToken ct)
    {
        if (!current.IsAuthenticated || current.UserId is not { } id) return false;
        var snapshot = await data.GetAccessSnapshotAsync(id, ct);
        return snapshot is { User.IsActive: true, User.IsFirstLogin: false, User.UserType: UserType.SuperAdmin, SuperAdminId: not null } &&
            snapshot.Roles.Contains(SystemRoleNames.SuperAdmin) && snapshot.Permissions.Contains(permission);
    }

    private void History(AccountRecoveryRequest recovery, AccountRecoveryStatus? from, Guid? actor = null, string? reason = null, Guid[]? evidence = null) =>
        data.Add(new AccountRecoveryHistory(Guid.NewGuid(), recovery.Id, recovery.EvidenceRevision, from, recovery.Status, actor, Now, reason,
            evidence is null ? null : JsonSerializer.Serialize(evidence)));

    private AccountRecoveryView View(AccountRecoveryRequest recovery) => new(recovery.Id,
        recovery.ClosedOnUtc is null && recovery.ExpiresOnUtc <= Now ? AccountRecoveryStatus.Expired : recovery.Status, recovery.EvidenceRevision,
        recovery.CreatedOnUtc, recovery.LastActivityOnUtc, recovery.ExpiresOnUtc, Convert.ToBase64String(recovery.RowVersion), recovery.Status == AccountRecoveryStatus.Completed);

    private static bool VersionMatches(AccountRecoveryRequest recovery, string? value) =>
        value is { Length: > 0 and <= 128 } && string.Equals(value, Convert.ToBase64String(recovery.RowVersion), StringComparison.Ordinal);
    private static Error Concurrency() => Error.Conflict("AccountRecovery.ConcurrencyConflict", "The recovery request changed. Reload it and try again.");
    private static Result<object> Fail(Error error) => Result<object>.Fail(error);
    private static Result<object> Ok(object value) => Result<object>.Ok(value);
}

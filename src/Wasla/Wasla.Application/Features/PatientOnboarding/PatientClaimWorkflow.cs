using System.Security.Cryptography;
using System.Text.Json;
using BuildingBlock.Application.Abstraction.Media;
using BuildingBlock.Domain.Results;
using Wasla.Application.Email;
using Wasla.Application.Security;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;

namespace Wasla.Application.Features.PatientOnboarding;

public sealed partial class PatientIdentityWorkflow
{
    private async Task<Result<object>> SubmitClaimAsync(PatientIdentityCommand command, string fingerprint, CancellationToken ct)
    {
        var p = command.Input; var proof = await ProofAsync(InputProof(p), PatientOnboardingAction.Claim, false, ct);
        if (proof is null || proof.Purpose == PatientOnboardingPurpose.ClaimAccess || p.EmailVerificationToken is not null && proof.Channel != VerificationChannel.Email ||
            proof.PatientReference is { } verifiedReference && p.PatientReference is { } suppliedReference && verifiedReference != suppliedReference)
            return Conflict("PatientOnboarding.TokenInvalidOrExpired");
        var replay = await store.ClaimReplayAsync(proof.Channel, proof.NormalizedEmail, command.IdempotencyKey!, ct);
        if (replay is not null) return replay.RequestFingerprint == fingerprint ? ClaimSubmitted(replay) : Conflict("PatientIdentity.IdempotencyKeyReused");
        if (proof.ConsumedOnUtc is not null) return Conflict("PatientOnboarding.TokenInvalidOrExpired");
        if (!ValidProfile(p, Now) || !PhoneNumberPolicy.TryOptional(p.PhoneNumber, out var nationalPhone, allowLandline: true)) return Invalid();
        if (Age(p.DateOfBirth, Now) < 16) return Result<object>.Fail(PatientIdentityErrors.Age("Patient.SelfRegistrationAgeRestricted"));
        var user = await SubjectAccountAsync(proof.Channel, proof.NormalizedEmail, ct);
        if (user is not null) return Conflict(user.UserType == UserType.Patient ? "Patient.AlreadyLinked" : "Identity.EmailOwnedByAnotherAccount");
        var target = proof.Channel == VerificationChannel.Email ? await store.PatientByEmailAsync(proof.NormalizedEmail, ct) : null;
        var reference = p.PatientReference ?? proof.PatientReference;
        if (target is null && reference is { } refId && (proof.Channel == VerificationChannel.Email || p.InPersonIdentityAttestationId is not null))
            target = await data.FindPatientByIdAsync(refId, ct);
        if (target is not null && await store.LinkByPatientAsync(target.Id, ct) is not null) return Conflict("Patient.AlreadyLinked");
        if (target is null && proof.Channel == VerificationChannel.Email)
        {
            var candidates = await store.MatchAsync(new(null, p.PhoneNumber, p.NameAr, p.DateOfBirth, p.Gender, OnlyUnlinked: true), 1, 20, true, ct);
            if (candidates.Total == 0) return Conflict("Patient.NoClaimableProfile");
            // Ambiguous soft matches remain unresolved for explicit reviewer selection.
        }
        if (!await SufficientSubmissionProofAsync(p, target?.Id, proof.Channel, proof.NormalizedEmail, ct)) return Result<object>.Fail(PatientIdentityErrors.Proof);
        if (await store.OpenClaimAsync(proof.Channel, proof.NormalizedEmail, target?.Id, null, ct)) return Conflict("PatientClaims.PendingAlreadyExists");
        var claim = new PatientClaimRequest(Guid.NewGuid(), target?.Id, proof.NormalizedEmail, reference, p.NameAr, p.DateOfBirth,
            p.Gender, nationalPhone, proof.Id, command.IdempotencyKey!, fingerprint, Now, proof.Channel, p.VerificationToken is not null);
        data.Add(claim); await AddEvidenceAsync(claim, p, ct);
        History(claim, null, PatientClaimAction.Submitted, null);
        if (!ConsumeProof(proof, PatientOnboardingAction.Claim, fingerprint)) return Conflict("PatientOnboarding.TokenInvalidOrExpired");
        await NotifyClaimAsync(claim, "submitted", ct);
        return ClaimSubmitted(claim);
    }
    private static Result<object> ClaimSubmitted(PatientClaimRequest c) => Ok(new { claimRequestId = c.Id, status = "PendingReview", c.SubmittedOnUtc, canAccessMedicalRecord = false });
    private async Task<bool> SufficientSubmissionProofAsync(PatientIdentityInput p, Guid? target, VerificationChannel channel, string destination, CancellationToken ct)
    {
        var provided = new List<PatientClaimEvidenceType>();
        if (p.IdentityFront is not null) provided.Add(PatientClaimEvidenceType.GovernmentIdFront);
        if (p.IdentityBack is not null) provided.Add(PatientClaimEvidenceType.GovernmentIdBack);
        if (p.BirthCertificate is not null) provided.Add(PatientClaimEvidenceType.BirthCertificate);
        if (p.GuardianRelationshipDocument is not null) provided.Add(PatientClaimEvidenceType.GuardianRelationshipEvidence);
        if (p.InPersonIdentityAttestationId is not null) provided.Add(PatientClaimEvidenceType.InPersonIdentityAttestation);
        if (!provided.Order().SequenceEqual(p.EvidenceTypes.Distinct().Order())) return false;
        var attested = false;
        if (p.InPersonIdentityAttestationId is { } id)
        {
            var a = await store.AttestationAsync(id, ct);
            attested = a is not null && a.Purpose == PatientIdentityAttestationPurpose.ClaimProof && a.PatientId == target &&
                a.ClaimantChannel == channel && a.VerifiedClaimantNormalizedEmail == destination && a.ExpiresOnUtc > Now &&
                await data.HasReceptionPracticeAccessAsync(a.ReceptionApplicationUserId, a.DoctorPracticeId, PermissionNames.PatientsRegistrationMatch, ct);
            if (!attested) return false;
        }
        var officialIdentity = p.IdentityFront is not null;
        return Age(p.DateOfBirth, Now) >= 18 ? officialIdentity || attested :
            (officialIdentity || p.BirthCertificate is not null) && (officialIdentity || attested);
    }
    private async Task AddEvidenceAsync(PatientClaimRequest claim, PatientIdentityInput p, CancellationToken ct)
    {
        foreach (var (upload, type) in new[] { (p.IdentityFront, PatientClaimEvidenceType.GovernmentIdFront), (p.IdentityBack, PatientClaimEvidenceType.GovernmentIdBack),
            (p.BirthCertificate, PatientClaimEvidenceType.BirthCertificate), (p.GuardianRelationshipDocument, PatientClaimEvidenceType.GuardianRelationshipEvidence) })
        {
            if (upload is null) continue;
            // Stream through the existing validator/storage; its configured size, signature and scanner rules are authoritative.
            var hash = await PatientIdentityUploadFingerprint.HashAsync(upload, ct);
            var stored = await media.SaveAsync(upload, new MediaStorageRequest($"PatientClaims/{claim.Id:N}/Evidence/{claim.EvidenceRevision}"), ct);
            compensation.Track(stored.Key);
            data.Add(new PatientClaimEvidence(Guid.NewGuid(), claim.Id, claim.EvidenceRevision, type, stored.Key, stored.ContentType,
                stored.Length, hash, PatientEvidenceUploaderType.Applicant, null, Now));
        }
        if (p.InPersonIdentityAttestationId is { } attestationId)
        {
            var a = (await store.AttestationAsync(attestationId, ct))!;
            data.Add(new PatientClaimEvidence(Guid.NewGuid(), claim.Id, claim.EvidenceRevision, PatientClaimEvidenceType.InPersonIdentityAttestation,
                null, null, null, null, PatientEvidenceUploaderType.Reception, a.ReceptionApplicationUserId, Now, attestationId));
        }
    }
    private async Task<Result<object>> ResubmitClaimAsync(PatientIdentityCommand command, string fingerprint, CancellationToken ct)
    {
        var proof = await ProofAsync(command.Token, PatientOnboardingAction.Claim, false, ct);
        var claim = command.Id is { } id ? await store.ClaimAsync(id, ct) : null;
        if (proof is null || claim is null || !MatchesClaimSubject(proof, claim)) return Result<object>.Fail(PatientIdentityErrors.NotFound);
        var previous = await store.MutationReplayAsync(proof.Channel, proof.NormalizedEmail, command.IdempotencyKey!, ct);
        if (previous is not null) return previous.IdempotencyFingerprint == fingerprint
            ? Ok(JsonSerializer.Deserialize<JsonElement>(previous.MutationResponseJson!)) : Conflict("PatientIdentity.IdempotencyKeyReused");
        if (proof.ConsumedOnUtc is not null) return proof.MutationIdempotencyKey == command.IdempotencyKey && proof.IdempotencyFingerprint == fingerprint && proof.MutationResponseJson is not null
            ? Ok(JsonSerializer.Deserialize<JsonElement>(proof.MutationResponseJson)) : Conflict("PatientOnboarding.TokenInvalidOrExpired");
        if (claim.Status != PatientClaimStatus.ModificationRequested || Now >= claim.LastActivityOnUtc.AddDays(Options.ClaimInactivityExpiryDays)) return Conflict("PatientClaims.InvalidState");
        if (!MatchesVersion(claim.RowVersion, command.Input.RowVersion)) return Conflict("PatientClaims.ConcurrencyConflict");
        // Corrections cannot silently change verified email or approved target. Applicant demographics stay as originally attested.
        if (command.Input.IdentityProfileCorrections is { } corrections)
        {
            var corrected = claim.CorrectApplicant(corrections.NameAr, corrections.DateOfBirth, corrections.Gender, corrections.PhoneNumber, Now);
            if (corrected.IsFailure) return Result<object>.Fail(corrected.Errors);
        }
        if (Age(claim.ApplicantDateOfBirth, Now) < 16) return Result<object>.Fail(PatientIdentityErrors.Age("Patient.SelfRegistrationAgeRestricted"));
        command.Input.DateOfBirth = claim.ApplicantDateOfBirth;
        if (!await SufficientSubmissionProofAsync(command.Input, claim.TargetPatientId, claim.ClaimantChannel, claim.ClaimantNormalizedEmail, ct)) return Result<object>.Fail(PatientIdentityErrors.Proof);
        var from = claim.Status; var result = claim.Resubmit(Now); if (result.IsFailure) return Result<object>.Fail(result.Errors);
        await AddEvidenceAsync(claim, command.Input, ct); History(claim, from, PatientClaimAction.Resubmitted, null, command.Input.Reason);
        if (!ConsumeProof(proof, PatientOnboardingAction.Claim, fingerprint)) return Conflict("PatientOnboarding.TokenInvalidOrExpired");
        await NotifyClaimAsync(claim, "resubmitted", ct);
        await data.SaveChangesAsync(ct);
        var response = new { claimRequestId = claim.Id, status = "PendingReview", revisionNumber = claim.EvidenceRevision, rowVersion = Convert.ToBase64String(claim.RowVersion) };
        proof.CompleteMutation(command.IdempotencyKey!, JsonSerializer.Serialize(response, StoredJson)); return Ok(response);
    }
    private async Task<Result<object>> DecideAsync(PatientIdentityCommand command, CancellationToken ct)
    {
        var claim = command.Id is { } id ? await store.ClaimAsync(id, ct) : null;
        if (claim is null) return Result<object>.Fail(PatientIdentityErrors.NotFound);
        if (!MatchesVersion(claim.RowVersion, command.Input.RowVersion)) return Conflict("PatientClaims.ConcurrencyConflict");
        if (claim.Status != PatientClaimStatus.PendingReview || Now >= claim.LastActivityOnUtc.AddDays(Options.ClaimInactivityExpiryDays)) return Conflict("PatientClaims.InvalidState");
        var p = command.Input;
        if (command.Operation == PatientIdentityMutation.Approve)
        {
            var target = await data.FindPatientByIdAsync(p.TargetPatientId, ct);
            if (target is null) return Result<object>.Fail(PatientIdentityErrors.NotFound);
            if (await store.LinkByPatientAsync(target.Id, ct) is not null) return Conflict("Patient.AlreadyLinked");
            if (claim.ClaimantChannel == VerificationChannel.Email && target.Email is not null && PatientIdentityEmail.Normalize(target.Email) != claim.ClaimantNormalizedEmail)
                return Conflict("Patient.IdentityConflict");
            if (claim.ClaimantChannel == VerificationChannel.WhatsApp && target.Email is not null && string.IsNullOrWhiteSpace(p.Reason))
                return Result<object>.Fail(PatientIdentityErrors.Proof);
            if (target.DateOfBirth != claim.ApplicantDateOfBirth || target.Gender != claim.ApplicantGender || Age(target.DateOfBirth, Now) < 16 ||
                claim.PatientReference is { } reference && reference != target.Id && string.IsNullOrWhiteSpace(p.Reason)) return Result<object>.Fail(PatientIdentityErrors.Proof);
            var existingAccount = await SubjectAccountAsync(claim.ClaimantChannel, claim.ClaimantNormalizedEmail, ct);
            if (existingAccount is not null) return Conflict(existingAccount.UserType == UserType.Patient
                ? "Identity.AlreadyRegistered" : "Identity.EmailOwnedByAnotherAccount");
            var emailPatient = claim.ClaimantChannel == VerificationChannel.Email ? await store.PatientByEmailAsync(claim.ClaimantNormalizedEmail, ct) : null;
            if (emailPatient is not null && emailPatient.Id != target.Id) return Conflict("Patient.IdentityConflict");
            if (await store.OpenClaimAsync(claim.ClaimantChannel, claim.ClaimantNormalizedEmail, target.Id, claim.Id, ct)) return Conflict("PatientClaims.PendingAlreadyExists");
            if (claim.ClaimantChannel == VerificationChannel.WhatsApp && await store.LiveMobileInvitationAsync(claim.ClaimantNormalizedEmail, ct) is not null)
                return Conflict("PatientActivation.PendingAlreadyExists");
            var evidence = (await store.EvidenceAsync(claim.Id, ct)).Where(e => e.RevisionNumber == claim.EvidenceRevision && e.RetiredOnUtc is null && e.PurgedOnUtc is null).ToArray();
            var reviewed = evidence.Where(e => p.ReviewedEvidenceIds.Contains(e.Id)).ToArray();
            if (reviewed.Length == 0 || p.ReviewedEvidenceIds.Distinct().Count() != reviewed.Length) return Result<object>.Fail(PatientIdentityErrors.Proof);
            var official = reviewed.Any(e => e.EvidenceType == PatientClaimEvidenceType.GovernmentIdFront);
            var attested = false;
            foreach (var e in reviewed.Where(e => e.IdentityAttestationId.HasValue))
            {
                var a = await store.AttestationAsync(e.IdentityAttestationId!.Value, ct);
                attested |= a is not null && a.Purpose == PatientIdentityAttestationPurpose.ClaimProof && a.PatientId == target.Id &&
                    a.ClaimantChannel == claim.ClaimantChannel && a.VerifiedClaimantNormalizedEmail == claim.ClaimantNormalizedEmail && a.ExpiresOnUtc > Now &&
                    await data.HasReceptionPracticeAccessAsync(a.ReceptionApplicationUserId, a.DoctorPracticeId, PermissionNames.PatientsRegistrationMatch, ct);
            }
            if (!(official || attested) || Age(target.DateOfBirth, Now) < 18 && !(official || reviewed.Any(e => e.EvidenceType == PatientClaimEvidenceType.BirthCertificate))) return Result<object>.Fail(PatientIdentityErrors.Proof);
            if (!await authenticationDelivery.CanIssueAsync(AuthenticationDeliveryPurpose.ActivationInvitation,
                claim.ClaimantChannel, claim.ClaimantNormalizedEmail, null, Now, ct)) return Result<object>.Fail(PatientIdentityErrors.Limited);
            var changed = claim.Decide(PatientClaimStatus.ApprovedPendingActivation, Actor, p.Reason, target.Id, Now, await ClaimTargetBindingAsync(target, ct));
            if (changed.IsFailure) return Result<object>.Fail(changed.Errors);
            History(claim, PatientClaimStatus.PendingReview, PatientClaimAction.Approved, Actor, p.Reason,
                JsonSerializer.Serialize(new { reviewedEvidenceIds = p.ReviewedEvidenceIds, targetPatientId = target.Id }));
            var invitation = await InviteAsync(PatientActivationPurpose.ApprovedClaim, null, claim.Id, claim.ClaimantNormalizedEmail, ct,
                channel: claim.ClaimantChannel, requiresOtp: claim.RequiresActivationOtp);
            await data.SaveChangesAsync(ct);
            return Ok(new { claimRequestId = claim.Id, status = "ApprovedPendingActivation", targetPatientId = target.Id, rowVersion = Convert.ToBase64String(claim.RowVersion), invitationExpiresOnUtc = invitation.ExpiresOnUtc });
        }
        var status = command.Operation == PatientIdentityMutation.Reject ? PatientClaimStatus.Rejected : PatientClaimStatus.ModificationRequested;
        var decision = claim.Decide(status, Actor, p.Reason, null, Now); if (decision.IsFailure) return Result<object>.Fail(decision.Errors);
        History(claim, PatientClaimStatus.PendingReview, status == PatientClaimStatus.Rejected ? PatientClaimAction.Rejected : PatientClaimAction.ModificationRequested, Actor, p.Reason);
        await NotifyClaimAsync(claim, status.ToString(), ct); await data.SaveChangesAsync(ct);
        return Ok(new { claimRequestId = claim.Id, status = status.ToString(), claim.ClosedOnUtc, rowVersion = Convert.ToBase64String(claim.RowVersion), canResubmit = status == PatientClaimStatus.ModificationRequested });
    }
    private static bool MatchesClaimSubject(PatientOnboardingChallenge proof, PatientClaimRequest claim) =>
        proof.Channel == claim.ClaimantChannel && proof.NormalizedEmail == claim.ClaimantNormalizedEmail &&
        (proof.Purpose == PatientOnboardingPurpose.ClaimAccess ? proof.PatientReference == claim.Id :
            proof.Id == claim.SourceChallengeId || !claim.RequiresActivationOtp &&
                (proof.PatientReference is null || proof.PatientReference == claim.PatientReference || proof.PatientReference == claim.TargetPatientId));

    private async Task<string> ClaimTargetBindingAsync(Patient target, CancellationToken ct)
    {
        var email = PatientIdentityEmail.Normalize(target.Email);
        var emailOwner = email is null ? null : (await store.UserByEmailAsync(email, ct))?.Id;
        return AuthenticationProofBinding.ClaimTarget(protector, target, emailOwner);
    }

    private async Task<(Patient? Patient, ApplicationUser? User, PatientClaimRequest? Claim)> ActivationContextAsync(
        PatientActivationInvitation invitation, CancellationToken ct)
    {
        if (invitation.Channel == VerificationChannel.WhatsApp && !AuthenticationOptions.MobileEnabled) return default;
        if (invitation.Purpose == PatientActivationPurpose.ReceptionFull)
        {
            var user = invitation.ApplicationUserId is { } userId ? await data.FindUserByIdAsync(userId, ct) : null;
            if (user is not { UserType: UserType.Patient, IsActive: false, IsFirstLogin: true }) return default;
            var link = await data.FindPatientAccountLinkAsync(user.Id, ct);
            if (link?.Source != PatientAccountLinkSource.ReceptionFullRegistration) return default;
            var patient = await data.FindPatientByIdAsync(link.PatientId, ct);
            if (patient is null || Age(patient.DateOfBirth, Now) < 18) return default;
            var matches = invitation.Channel == VerificationChannel.Email
                ? user.Email == invitation.NormalizedEmail && PatientIdentityEmail.Normalize(patient.Email) == invitation.NormalizedEmail
                : user.Email is null && PhoneNumberPolicy.Normalize(user.PhoneNumber)?.National == invitation.NormalizedEmail;
            if (!matches) return default;
            return (patient, user, null);
        }

        var claim = invitation.ClaimRequestId is { } claimId ? await store.ClaimAsync(claimId, ct) : null;
        if (claim is not { Status: PatientClaimStatus.ApprovedPendingActivation, ApprovedTargetPatientId: not null } ||
            Now >= claim.LastActivityOnUtc.AddDays(Options.ClaimInactivityExpiryDays) ||
            claim.ClaimantChannel != invitation.Channel || claim.ClaimantNormalizedEmail != invitation.NormalizedEmail) return default;
        var target = await data.FindPatientByIdAsync(claim.ApprovedTargetPatientId.Value, ct);
        if (target is null || Age(target.DateOfBirth, Now) < 16 || target.DateOfBirth != claim.ApplicantDateOfBirth ||
            target.Gender != claim.ApplicantGender || await store.LinkByPatientAsync(target.Id, ct) is not null ||
            claim.ApprovedIdentityBinding is { } binding && binding != await ClaimTargetBindingAsync(target, ct))
            return default;
        if (invitation.Channel == VerificationChannel.Email &&
            (target.Email is not null && PatientIdentityEmail.Normalize(target.Email) != invitation.NormalizedEmail ||
                await store.PatientByEmailAsync(invitation.NormalizedEmail, ct) is { } other && other.Id != target.Id))
            return default;
        return (target, null, claim);
    }

    private Task<PatientActivationInvitation?> ReadInvitationAsync(string? token, CancellationToken ct) =>
        token is { Length: > 0 and <= 500 } ? store.InvitationAsync(InvitationHash(token), ct) : Task.FromResult<PatientActivationInvitation?>(null);

    private async Task<Result<object>> StartActivationAsync(PatientIdentityInput p, CancellationToken ct)
    {
        var invitation = await ReadInvitationAsync(p.InvitationToken, ct);
        if (invitation is null || !invitation.RequiresOtp || !invitation.CanActivate(Now) ||
            (await ActivationContextAsync(invitation, ct)).Patient is null)
            return Ok(new { requestId = Guid.NewGuid(), message = Wasla.Domain.Resources.ErrorMessage.PatientIdentityStartAccepted });
        return await IssueOnboardingOtpAsync(PatientOnboardingPurpose.Activation, AuthenticationDeliveryPurpose.ActivationVerification,
            invitation.Channel, invitation.NormalizedEmail, invitation.ApplicationUserId, invitation.Id, ct);
    }

    private async Task<Result<object>> ActivateAsync(PatientIdentityCommand command, CancellationToken ct)
    {
        var p = command.Input;
        var key = string.IsNullOrEmpty(command.IdempotencyKey) ? null : command.IdempotencyKey;
        if (key is not null && !IsUuid(key)) return Invalid();
        var invitation = await ReadInvitationAsync(p.InvitationToken, ct);
        if (invitation is null) return Conflict("PatientActivation.InvalidOrExpired");
        var fingerprint = key is null ? null : protector.HashResetToken("patient-identity:activation-replay:" + JsonSerializer.Serialize(new
        { invitation.Id, p.VerificationToken, p.Password, p.ConfirmPassword }));
        if (key is not null && invitation.CompletionKey == key && invitation.CompletedPatientId is { } replayPatient && invitation.CompletedAccountId is { } replayAccount)
            return invitation.CompletionFingerprint == fingerprint ? Activated(replayPatient, replayAccount) : Conflict("PatientIdentity.IdempotencyKeyReused");
        if (!invitation.CanActivate(Now)) return Conflict("PatientActivation.InvalidOrExpired");
        var proof = invitation.RequiresOtp ? await ProofAsync(p.VerificationToken, PatientOnboardingAction.Activate, true, ct) : null;
        if (invitation.RequiresOtp && (proof?.PatientReference != invitation.Id || proof.Channel != invitation.Channel ||
            proof.NormalizedEmail != invitation.NormalizedEmail || proof.ApplicationUserId != invitation.ApplicationUserId))
            return Conflict("PatientActivation.InvalidOrExpired");
        if (p.Password is null || p.Password != p.ConfirmPassword || !passwords.IsStrongPassword(p.Password)) return Invalid();
        var (patient, user, claim) = await ActivationContextAsync(invitation, ct);
        if (patient is null) return Conflict("PatientActivation.InvalidOrExpired");
        var existing = await SubjectAccountAsync(invitation.Channel, invitation.NormalizedEmail, ct);
        if (existing is not null && existing.Id != user?.Id) return Conflict("Identity.AlreadyRegistered");
        var hash = await passwords.HashAsync(p.Password, ct);
        var now = Now;
        if (!invitation.CanActivate(now) || proof is not null && !ConsumeProof(proof, PatientOnboardingAction.Activate, invitation.Id.ToString("N")))
            return Conflict("PatientActivation.InvalidOrExpired");
        if (user is not null)
        {
            var activation = user.CompletePatientActivation(invitation.Channel, invitation.NormalizedEmail, hash, now);
            if (activation.IsFailure) return Result<object>.Fail(activation.Errors);
        }
        else if (claim is not null)
        {
            var role = await data.FindRoleByNameAsync(SystemRoleNames.Patient, ct);
            if (role is null) return Conflict("Identity.SecurityDataMissing");
            var name = await InternalUserNameAsync(ct);
            if (name is null) return Conflict("Identity.UserNameAlreadyExists");
            var contact = invitation.Channel == VerificationChannel.WhatsApp ? invitation.NormalizedEmail :
                PhoneNumberPolicy.Normalize(patient.PhoneNumber)?.National ?? PhoneNumberPolicy.Normalize(claim.ApplicantPhoneNumber)?.National;
            if (contact is null) return Result<object>.Fail(PatientErrors.ContactRequired);
            var created = ApplicationUser.CreateVerifiedPatient(Guid.NewGuid(), name, invitation.NormalizedEmail, invitation.Channel, contact, hash, now);
            if (created.IsFailure) return Result<object>.Fail(created.Errors);
            user = created.Value;
            if (invitation.Channel == VerificationChannel.Email)
            {
                var update = patient.UpdateProfile(patient.NameAr, patient.NameEn, patient.PhoneNumber, invitation.NormalizedEmail);
                if (update.IsFailure) return Invalid();
            }
            data.Add(user);
            data.Add(new UserRole(Guid.NewGuid(), user.Id, role.Id));
            data.Add(PatientAccountLink.Create(Guid.NewGuid(), user.Id, patient.Id, PatientAccountLinkSource.PatientClaim, now).Value);
            var linked = claim.Link(user.Id, now);
            if (linked.IsFailure) return Result<object>.Fail(linked.Errors);
            History(claim, PatientClaimStatus.ApprovedPendingActivation, PatientClaimAction.Activated, null);
        }
        else return Conflict("PatientActivation.InvalidOrExpired");
        invitation.Consume(now, key, fingerprint, patient.Id, user.Id);
        return Activated(patient.Id, user.Id);
    }

    private static Result<object> Activated(Guid patientId, Guid applicationUserId) =>
        Ok(new { patientId, applicationUserId, accountStatus = "Active", requiresLogin = true });

    private async Task<Result<object>> ResendAsync(PatientIdentityCommand command, CancellationToken ct)
    {
        var p = command.Input;
        var channel = p.Channel ?? VerificationChannel.Email;
        var destination = AuthenticationDestination.Normalize(channel, p.Destination ?? p.Email);
        if (destination is null || p.Email is not null && (p.Destination is not null || channel != VerificationChannel.Email)) return Invalid();
        if (channel == VerificationChannel.WhatsApp && !AuthenticationOptions.MobileEnabled) return AcceptedResend();
        Guid? userId = null;
        PatientClaimRequest? claim = null;
        if (command.Id is { } claimId)
        {
            var proof = await ProofAsync(p.VerificationToken, PatientOnboardingAction.Claim, false, ct);
            claim = await store.ClaimAsync(claimId, ct);
            if (proof is null || claim is null || !MatchesClaimSubject(proof, claim) || proof.Channel != channel || proof.NormalizedEmail != destination)
                return AcceptedResend();
        }
        else if (channel == VerificationChannel.Email)
        {
            userId = (await store.UserByEmailAsync(destination, ct))?.Id;
        }
        else
        {
            userId = (await store.LiveMobileInvitationAsync(destination, ct))?.ApplicationUserId;
        }
        if (userId is null && claim is null) return AcceptedResend();
        var active = await store.LiveInvitationsAsync(claim?.Id, userId, ct);
        var previous = active.SingleOrDefault();
        if (previous is null || previous.Channel != channel || previous.NormalizedEmail != destination ||
            (await ActivationContextAsync(previous, ct)).Patient is null) return AcceptedResend();
        var replay = await store.ActivationResendAsync(command.IdempotencyKey!, ct);
        if (replay is not null)
            return replay.Channel == channel && replay.NormalizedEmail == destination && replay.ApplicationUserId == userId &&
                replay.ClaimRequestId == claim?.Id ? AcceptedResend() : Conflict("PatientIdentity.IdempotencyKeyReused");
        var now = Now;
        if (previous.CreatedOnUtc.AddSeconds(AuthenticationOptions.ResendCooldownSeconds) > now ||
            !await authenticationDelivery.CanIssueAsync(AuthenticationDeliveryPurpose.ActivationInvitation, channel, destination, userId, now, ct))
            return AcceptedResend();
        previous.Revoke(now);
        await data.SaveChangesAsync(ct);
        var resent = await InviteAsync(previous.Purpose, userId, claim?.Id, destination, ct, previous.SendCount + 1, channel, previous.RequiresOtp);
        resent.StampResend(command.IdempotencyKey!);
        claim?.InvitationResent(now);
        return AcceptedResend();
    }
    private static Result<object> AcceptedResend() => Ok(new { message = Wasla.Domain.Resources.ErrorMessage.PatientIdentityResendAccepted });
    private void History(PatientClaimRequest claim, PatientClaimStatus? from, PatientClaimAction action, Guid? actor, string? reason = null, string? metadata = null) =>
        data.Add(new PatientClaimHistory(Guid.NewGuid(), claim.Id, claim.EvidenceRevision, from, claim.Status, action, actor, Now, reason, metadata));
    private Task NotifyClaimAsync(PatientClaimRequest claim, string action, CancellationToken ct) =>
        claim.ClaimantChannel != VerificationChannel.Email ? Task.CompletedTask :
        QueueEmailAsync($"patient-claim-decision:{claim.Id:N}:{claim.EvidenceRevision}:{action}",
            claim.ClaimantNormalizedEmail, new PatientIdentityClaimUpdateEmail(), ct);
    private static bool MatchesVersion(byte[] actual, string? supplied)
    {
        try { return supplied is not null && Convert.FromBase64String(supplied).AsSpan().SequenceEqual(actual); } catch (FormatException) { return false; }
    }
    private async Task<Result<object>> ResolveDuplicateAsync(PatientIdentityCommand command, CancellationToken ct)
    {
        var item = command.Id is { } id ? await store.DuplicateAsync(id, ct) : null;
        if (item is null) return Result<object>.Fail(PatientIdentityErrors.NotFound);
        if (!MatchesVersion(item.RowVersion, command.Input.RowVersion)) return Conflict("PatientClaims.ConcurrencyConflict");
        var result = item.Resolve(command.Input.Resolution, Actor, command.Input.Reason ?? "", Now);
        if (result.IsFailure) return Result<object>.Fail(result.Errors);
        data.Add(new Wasla.Domain.Archives.ArchiveAuditEvent("PatientDuplicateResolved", "PatientDuplicateCase", item.Id, null, Actor, Now,
            reasonHash: Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(command.Input.Reason ?? ""))), outcome: item.Status.ToString()));
        await data.SaveChangesAsync(ct); return Ok(new { caseId = item.Id, status = item.Status.ToString(), rowVersion = Convert.ToBase64String(item.RowVersion) });
    }
}

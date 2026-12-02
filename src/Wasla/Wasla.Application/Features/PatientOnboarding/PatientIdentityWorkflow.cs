using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Encryption;
using BuildingBlock.Application.Abstraction.Media;
using BuildingBlock.Application.Abstraction.Security;
using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Features.Practices;
using Wasla.Application.Media;
using Wasla.Application.Persistence;
using Wasla.Application.Security;
using Wasla.Domain.Common;
using Wasla.Domain.Medications;
using Wasla.Domain.Patients;
using Wasla.Domain.Resources;
using Wasla.Domain.Security;

namespace Wasla.Application.Features.PatientOnboarding;

public sealed record VerifiedPatientRegistrationResponse(Guid PatientId, Guid ApplicationUserId, string AccountStatus = "Active", bool EmailEnrollmentRequired = false);
public sealed record ReceptionFullRegistrationResponse(Guid PatientId, Guid ApplicationUserId, string ProfileType, string AccountStatus,
    string? ActivationEmailMasked, DateTime InvitationExpiresOnUtc, VerificationChannel ActivationChannel = VerificationChannel.Email,
    string? ActivationDestinationMasked = null);
public sealed record PatientIdentityAttestationResponse(Guid PatientId, Guid AttestationId, DateTime? ExpiresOnUtc);

public sealed partial class PatientIdentityWorkflow(IWaslaDataStore data, IPatientIdentityStore store, ICurrentUser current,
    IReceptionPracticeAuthorizationService reception, IPasswordResetProtector protector, IPasswordService passwords,
    IMediaService media, IPrivateMediaReader privateMedia, IEmailNotificationFactory emailFactory, IEmailOutbox outbox, IDateTimeProvider clock,
    IOptions<PatientIdentityOptions> options, IPatientIdentityMediaCompensation compensation,
    IOptionsMonitor<PatientAuthenticationOptions> authenticationOptions, IAuthenticationMessageDelivery authenticationDelivery)
    : ICommandHandler<PatientIdentityCommand, object>, IQueryHandler<PatientIdentityQuery, object>
{
    private static readonly System.Diagnostics.Metrics.Meter IdentityMeter = new("Wasla.PatientIdentity.Onboarding");
    private static readonly System.Diagnostics.Metrics.Counter<long> IdentityOperations = IdentityMeter.CreateCounter<long>("patient_identity_operations");
    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web);
    private PatientIdentityOptions Options => options.Value;
    private PatientAuthenticationOptions AuthenticationOptions => authenticationOptions.CurrentValue;
    private DateTime Now => clock.UtcNow;
    private Guid Actor => current.UserId ?? Guid.Empty;
    private static Result<object> Ok(object value) => Result<object>.Ok(value);
    private static Result<object> Conflict(string code) => Result<object>.Fail(PatientIdentityErrors.Conflict(code));
    private static Result<object> Invalid() => Result<object>.Fail(PatientIdentityErrors.Invalid);
    public string ContinuationHash(string token) => protector.HashResetToken("patient-identity:continuation:" + token);
    private string InvitationHash(string token) => protector.HashResetToken("patient-identity:activation:" + token);
    private static string OtpScope(PatientOnboardingChallenge c, string otp) => c.ContextBoundOtp
        ? BoundOtp(c.Id, c.Purpose, c.Channel, c.NormalizedEmail, c.ApplicationUserId, c.PatientReference, c.CreatedOnUtc, c.OtpExpiresOnUtc, otp)
        : $"patient-identity:otp:{c.Id:N}:{(int)c.Purpose}:{c.NormalizedEmail}:{otp}";
    private static string BoundOtp(Guid id, PatientOnboardingPurpose purpose, VerificationChannel channel, string destination,
        Guid? userId, Guid? reference, DateTime created, DateTime expires, string otp) =>
        FormattableString.Invariant($"patient-identity:otp:v2:{id:N}:{(int)purpose}:{(int)channel}:{userId:N}:{reference:N}:{created.Ticks}:{expires.Ticks}:{destination}:{otp}");

    private Task<ApplicationUser?> SubjectAccountAsync(VerificationChannel channel, string destination, CancellationToken ct) =>
        channel == VerificationChannel.Email ? store.UserByEmailAsync(destination, ct) : data.FindPatientUserByVerifiedMobileAsync(destination, ct);

    private static string? InputProof(PatientIdentityInput input) => input.VerificationToken ?? input.EmailVerificationToken;

    private static bool RegistrationSubjectMatches(PatientOnboardingChallenge proof, PatientIdentityInput input) =>
        (input.Channel is null || input.Channel == proof.Channel) &&
        (proof.Channel == VerificationChannel.Email
            ? proof.NormalizedEmail == PatientIdentityEmail.Normalize(input.Email)
            : input.EmailVerificationToken is null && proof.NormalizedEmail == PhoneNumberPolicy.Normalize(input.PhoneNumber)?.National);
    private static bool IsUuid(string? key) => key is { Length: <= 100 } && Guid.TryParse(key, out _);
    private static bool ValidProfile(PatientIdentityInput p, DateTime now) => !string.IsNullOrWhiteSpace(p.NameAr) && p.NameAr.Trim().Length <= 200 &&
        p.NameEn?.Length is not > 200 && p.DateOfBirth != default && p.DateOfBirth <= DateOnly.FromDateTime(now) && p.Gender is Gender.Male or Gender.Female &&
        p.PhoneNumber?.Length is not > 30 && PatientIdentityEmail.IsValid(PatientIdentityEmail.Normalize(p.Email));
    private static int Age(DateOnly dob, DateTime now) { var today = DateOnly.FromDateTime(now); var age = today.Year - dob.Year; return dob > today.AddYears(-age) ? age - 1 : age; }
    public async Task<Result<object>> Handle(PatientIdentityCommand command, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(command.Operation) || command.Input is null) return Invalid();
        if (command.Operation == PatientIdentityMutation.Register && string.IsNullOrWhiteSpace(InputProof(command.Input))) return Conflict("PatientOnboarding.VerificationRequired");
        if (command.Input.EmailVerificationToken is not null && command.Input.VerificationToken is not null) return Invalid();
        if (command.Operation is not (PatientIdentityMutation.Start or PatientIdentityMutation.Verify or PatientIdentityMutation.Activate or PatientIdentityMutation.StartActivation) && !IsUuid(command.IdempotencyKey)) return Invalid();
        await store.LockAsync(cancellationToken);
        var p = command.Input;
        // Each mutation performs live authorization before looking up a replay.
        var permission = command.Operation switch { PatientIdentityMutation.Full => PermissionNames.PatientsRegisterFull,
            PatientIdentityMutation.ConfirmReuse or PatientIdentityMutation.ConfirmClaimIdentity => PermissionNames.PatientsRegistrationMatch,
            PatientIdentityMutation.Approve => PermissionNames.PatientClaimsApprove, PatientIdentityMutation.Reject => PermissionNames.PatientClaimsReject,
            PatientIdentityMutation.Modify => PermissionNames.PatientClaimsRequestModification, PatientIdentityMutation.ResolveDuplicate => PermissionNames.PatientDuplicatesResolve, _ => null };
        if (permission is not null)
        {
            var access = permission.StartsWith("Patients.", StringComparison.Ordinal) ? await reception.AuthorizeAsync(p.DoctorPracticeId, permission, cancellationToken) : await AdminAsync(permission, cancellationToken);
            if (access.IsFailure) return Result<object>.Fail(access.Errors);
        }
        var fingerprint = await FingerprintAsync(command, cancellationToken);
        var memoOperation = "PatientIdentity:" + command.Operation;
        var useMemo = permission is not null;
        if (useMemo)
        {
            var previous = await store.OperationAsync(Actor, memoOperation, command.IdempotencyKey!, cancellationToken);
            if (previous is not null) return previous.RequestFingerprint == fingerprint && previous.ResponseJson is not null
                ? Ok(JsonSerializer.Deserialize<JsonElement>(previous.ResponseJson)) : Conflict("PatientIdentity.IdempotencyKeyReused");
        }
        var result = command.Operation switch
        {
            PatientIdentityMutation.Start => await StartAsync(p, cancellationToken), PatientIdentityMutation.Verify => await VerifyAsync(p, cancellationToken),
            PatientIdentityMutation.Register => await RegisterAsync(command, fingerprint, cancellationToken), PatientIdentityMutation.Full => await FullAsync(p, cancellationToken),
            PatientIdentityMutation.ConfirmReuse => await AttestAsync(p, false, cancellationToken), PatientIdentityMutation.ConfirmClaimIdentity => await AttestAsync(p, true, cancellationToken),
            PatientIdentityMutation.SubmitClaim => await SubmitClaimAsync(command, fingerprint, cancellationToken), PatientIdentityMutation.ResubmitClaim => await ResubmitClaimAsync(command, fingerprint, cancellationToken),
            PatientIdentityMutation.Activate => await ActivateAsync(command, cancellationToken), PatientIdentityMutation.Resend => await ResendAsync(command, cancellationToken),
            PatientIdentityMutation.StartActivation => await StartActivationAsync(p, cancellationToken),
            PatientIdentityMutation.Approve or PatientIdentityMutation.Reject or PatientIdentityMutation.Modify => await DecideAsync(command, cancellationToken),
            PatientIdentityMutation.ResolveDuplicate => await ResolveDuplicateAsync(command, cancellationToken), _ => Invalid()
        };
        if (result.IsSuccess && useMemo)
        {
            var memo = MedicationIdempotencyRecord.Create(Actor, memoOperation, command.IdempotencyKey!, fingerprint, Now);
            memo.Complete(JsonSerializer.Serialize(result.Value, StoredJson)); data.Add(memo);
        }
        if (result.IsSuccess) await data.SaveChangesAsync(cancellationToken);
        IdentityOperations.Add(1, new KeyValuePair<string, object?>("operation", command.Operation.ToString()),
            new KeyValuePair<string, object?>("outcome", result.IsFailure || result.Value is PatientOtpVerificationFailure ? "Rejected" : "Accepted"));
        return result;
    }
    private async Task<string> FingerprintAsync(PatientIdentityCommand c, CancellationToken ct)
    {
        var p = c.Input;
        var files = new List<object?>();
        foreach (var file in new[] { p.ProfileImage, p.IdentityFront, p.IdentityBack, p.BirthCertificate, p.GuardianRelationshipDocument, p.PersonalIdFrontImage, p.PersonalIdBackImage })
            files.Add(file is null ? null : new { file.FileName, file.ContentType, file.Length, sha256 = await PatientIdentityUploadFingerprint.HashAsync(file, ct) });
        var value = JsonSerializer.Serialize(new { c.Operation, c.Id, p.Email, p.UserName, p.NameAr, p.NameEn, p.DateOfBirth, p.Gender, p.PhoneNumber,
            p.DoctorPracticeId, p.PatientId, p.TargetPatientId, p.VerifiedInPerson, p.VerificationBasis, p.VerificationNote, p.MatchReviewOutcome, p.MatchReviewReason,
            p.PrimaryContactNameAr, p.PrimaryContactNameEn, p.PrimaryContactPhoneNumber, p.PrimaryContactEmail, p.PrimaryContactRelationshipType, p.PrimaryContactIsPrimary, p.PrimaryContactLinkedPatientId, p.EvidenceTypes, p.IdentityProfileCorrections,
            p.PatientReference, p.InPersonIdentityAttestationId, p.RowVersion, p.Reason, p.Resolution, p.ReviewedEvidenceIds,
            Password = protector.HashResetToken("patient-identity:fingerprint:" + (p.Password ?? "")),
            ConfirmPassword = protector.HashResetToken("patient-identity:fingerprint:" + (p.ConfirmPassword ?? "")), Files = files });
        if (p.Channel is not null || p.Destination is not null)
            value += JsonSerializer.Serialize(new { p.Channel, p.Destination });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
    private async Task<Result> AdminAsync(string permission, CancellationToken cancellationToken)
    {
        var snapshot = Actor == Guid.Empty ? null : await data.GetAccessSnapshotAsync(Actor, cancellationToken);
        return snapshot is { User.IsActive: true, User.IsFirstLogin: false, User.UserType: UserType.SuperAdmin, SuperAdminId: not null } &&
            snapshot.Roles.Contains(SystemRoleNames.SuperAdmin) && snapshot.Permissions.Contains(permission)
            ? Result.Ok() : Result.Fail(PatientIdentityErrors.Denied);
    }
    public async Task<PatientOnboardingChallenge?> ProofAsync(string? token, PatientOnboardingAction action, bool mutation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 500) return null;
        var c = await store.ContinuationAsync(ContinuationHash(token), cancellationToken);
        return c is not null && (c.Channel != VerificationChannel.WhatsApp || AuthenticationOptions.MobileEnabled) && c.CanUse(action, Now, mutation) ? c : null;
    }
    internal bool ConsumeProof(PatientOnboardingChallenge proof, PatientOnboardingAction action, string fingerprint)
    {
        var consumedAt = Now;
        if (!proof.CanUse(action, consumedAt)) return false;
        proof.Consume(consumedAt, fingerprint); return true;
    }
    private async Task<Result<object>> StartAsync(PatientIdentityInput p, CancellationToken cancellationToken)
    {
        var channel = p.Channel ?? VerificationChannel.Email;
        var destination = AuthenticationDestination.Normalize(channel, p.Destination ?? p.Email);
        if (destination is null || p.Email is not null && (channel != VerificationChannel.Email || p.Destination is not null) ||
            p.Purpose is not (PatientOnboardingPurpose.Register or PatientOnboardingPurpose.Claim or PatientOnboardingPurpose.EmailChange or PatientOnboardingPurpose.ClaimAccess) ||
            p.Purpose != PatientOnboardingPurpose.Claim && p.PatientReference is not null ||
            (p.Purpose == PatientOnboardingPurpose.ClaimAccess) != (p.ClaimRequestId is not null) ||
            p.Purpose == PatientOnboardingPurpose.EmailChange && channel != VerificationChannel.Email) return Invalid();
        Guid? userId = null;
        if (p.Purpose == PatientOnboardingPurpose.EmailChange)
        {
            var snapshot = Actor == Guid.Empty ? null : await data.GetAccessSnapshotAsync(Actor, cancellationToken);
            if (snapshot is not { User.IsActive: true, User.IsFirstLogin: false, User.UserType: UserType.Patient, PatientId: not null })
                return Result<object>.Fail(snapshot is { User.IsActive: true } ? PatientErrors.AccessForbidden
                    : Error.Unauthorized("Auth.AuthenticationRequired", ErrorMessage.AuthenticationRequired));
            userId = Actor;
        }
        var purpose = p.Purpose switch
        {
            PatientOnboardingPurpose.Register => AuthenticationDeliveryPurpose.Registration,
            PatientOnboardingPurpose.Claim => AuthenticationDeliveryPurpose.Claim,
            PatientOnboardingPurpose.ClaimAccess => AuthenticationDeliveryPurpose.ClaimAccess,
            _ => AuthenticationDeliveryPurpose.ProfileEmailVerification
        };
        if (p.ClaimRequestId is { } id)
        {
            var claim = await store.ClaimAsync(id, cancellationToken);
            if (claim is null || claim.ClaimantChannel != channel || claim.ClaimantNormalizedEmail != destination)
                return Ok(new { requestId = Guid.NewGuid(), message = ErrorMessage.PatientIdentityStartAccepted });
        }
        return await IssueOnboardingOtpAsync(p.Purpose, purpose, channel, destination, userId, p.ClaimRequestId ?? p.PatientReference, cancellationToken);
    }

    internal async Task<Result<object>> IssueOnboardingOtpAsync(PatientOnboardingPurpose purpose, AuthenticationDeliveryPurpose deliveryPurpose,
        VerificationChannel channel, string destination, Guid? userId, Guid? reference, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var now = Now;
        var limits = AuthenticationOptions;
        if (!await authenticationDelivery.CanIssueAsync(deliveryPurpose, channel, destination, userId, now, cancellationToken))
            return Ok(new { requestId = id, message = ErrorMessage.PatientIdentityStartAccepted });
        var recent = await store.RecentChallengesAsync(channel, destination, purpose, userId, reference, now.AddHours(-2), cancellationToken);
        foreach (var old in recent.Where(x => x.InvalidatedOnUtc is null && x.ConsumedOnUtc is null)) old.Invalidate(now);
        var otp = protector.GenerateOtp(limits.OtpLength);
        var expires = now.AddMinutes(limits.OtpLifetimeMinutes);
        var hash = protector.HashOtp(BoundOtp(id, purpose, channel, destination, userId, reference, now, expires, otp));
        data.Add(new PatientOnboardingChallenge(id, purpose, destination, userId, reference, hash, now, expires, limits.MaximumAttempts, channel, true));
        await authenticationDelivery.QueueAsync(deliveryPurpose, id, channel, destination, userId, otp,
            expires, new PatientEmailVerificationEmail(otp, limits.OtpLifetimeMinutes), cancellationToken);
        return Ok(new { requestId = id, message = ErrorMessage.PatientIdentityStartAccepted });
    }
    private async Task<Result<object>> VerifyAsync(PatientIdentityInput p, CancellationToken cancellationToken)
    {
        var c = await store.ChallengeAsync(p.RequestId, cancellationToken);
        var recoveryScope = p.Purpose is PatientOnboardingPurpose.RecoveryIntake or PatientOnboardingPurpose.RecoveryCompletion;
        if (c is null || (c.Purpose is PatientOnboardingPurpose.RecoveryIntake or PatientOnboardingPurpose.RecoveryCompletion) != recoveryScope ||
            recoveryScope && p.Purpose != c.Purpose || p.Channel is { } requiredChannel && (c.Channel != requiredChannel || c.Purpose == PatientOnboardingPurpose.Activation) ||
            c.Channel == VerificationChannel.WhatsApp && !AuthenticationOptions.MobileEnabled || !c.CanVerify(Now))
            return Ok(new PatientOtpVerificationFailure(c is { AttemptCount: var attempts, Purpose: not PatientOnboardingPurpose.ClaimAccess } && attempts >= c.MaxAttempts
            ? Error.RateLimit("PatientOnboarding.TooManyAttempts", ErrorMessage.PatientIdentityRateLimited, TimeSpan.FromSeconds(60)) : PatientIdentityErrors.Otp));
        if (c.Purpose == PatientOnboardingPurpose.RecoveryCompletion)
        {
            var recovery = p.PatientReference == c.PatientReference && c.PatientReference is { } id ? await store.RecoveryAsync(id, cancellationToken) : null;
            var recoveryUser = c.ApplicationUserId is { } account ? await data.FindUserByIdAsync(account, cancellationToken) : null;
            if (recovery is null || recoveryUser is null || recovery.Status != AccountRecoveryStatus.ApprovedPendingVerification || !recovery.IsOpen(Now) ||
                recovery.AccountId != recoveryUser.Id || recovery.ReplacementMobile != c.NormalizedEmail ||
                !AccountRecoveryProof.CanTrack(protector, recovery, p.VerificationToken) ||
                recovery.AccountBinding != AuthenticationProofBinding.Account(protector, recoveryUser))
                return Ok(new PatientOtpVerificationFailure(PatientIdentityErrors.Otp));
        }
        if (p.Otp is not { Length: >= 6 and <= 9 } || !p.Otp.All(char.IsAsciiDigit) || !protector.VerifyOtp(OtpScope(c, p.Otp), c.OtpHash))
        {
            c.FailedAttempt(Now);
            // Success envelope commits failed-attempt accounting; API maps this internal outcome to ProblemDetails afterwards.
            return Ok(new PatientOtpVerificationFailure(c.Purpose != PatientOnboardingPurpose.ClaimAccess && c.AttemptCount >= c.MaxAttempts
                ? Error.RateLimit("PatientOnboarding.TooManyAttempts", ErrorMessage.PatientIdentityRateLimited, TimeSpan.FromSeconds(60)) : PatientIdentityErrors.Otp));
        }
        var user = await SubjectAccountAsync(c.Channel, c.NormalizedEmail, cancellationToken);
        var patient = c.Channel == VerificationChannel.Email ? await store.PatientByEmailAsync(c.NormalizedEmail, cancellationToken) : null;
        var action = user is not null ? user.UserType == UserType.Patient ? PatientOnboardingAction.LoginOrRecovery : PatientOnboardingAction.IdentityConflict :
            patient is not null ? await store.LinkByPatientAsync(patient.Id, cancellationToken) is not null ? PatientOnboardingAction.LoginOrRecovery : PatientOnboardingAction.Claim : PatientOnboardingAction.RegisterNew;
        // Email proof authorizes intake only. N06 evaluates reference, demographics and evidence.
        if (c.Purpose == PatientOnboardingPurpose.Claim && user is null && patient is null)
            action = PatientOnboardingAction.Claim;
        if (c.Purpose == PatientOnboardingPurpose.EmailChange)
        {
            if (c.ApplicationUserId != Actor || (await data.GetAccessSnapshotAsync(Actor, cancellationToken)) is not { User.IsActive: true, User.UserType: UserType.Patient, PatientId: not null })
                return Ok(new PatientOtpVerificationFailure(PatientIdentityErrors.Otp));
            action = PatientOnboardingAction.EmailChange;
        }
        if (c.Purpose == PatientOnboardingPurpose.Activation)
        {
            var invitation = c.PatientReference is { } id ? await store.InvitationByIdAsync(id, cancellationToken) : null;
            if (invitation is null || !invitation.CanActivate(Now) || invitation.Channel != c.Channel || invitation.NormalizedEmail != c.NormalizedEmail ||
                (await ActivationContextAsync(invitation, cancellationToken)).Patient is null)
                return Ok(new PatientOtpVerificationFailure(PatientIdentityErrors.Otp));
            action = PatientOnboardingAction.Activate;
        }
        if (c.Purpose == PatientOnboardingPurpose.RecoveryIntake) action = PatientOnboardingAction.RecoverAccount;
        if (c.Purpose == PatientOnboardingPurpose.RecoveryCompletion) action = PatientOnboardingAction.CompleteRecovery;
        if (c.Purpose == PatientOnboardingPurpose.ClaimAccess)
        {
            var claim = c.PatientReference is { } id ? await store.ClaimAsync(id, cancellationToken) : null;
            if (claim is null || claim.ClaimantChannel != c.Channel || claim.ClaimantNormalizedEmail != c.NormalizedEmail)
                return Ok(new PatientOtpVerificationFailure(PatientIdentityErrors.Otp));
            action = PatientOnboardingAction.Claim;
        }
        var verifiedAt = Now;
        if (!c.CanVerify(verifiedAt)) return Ok(new PatientOtpVerificationFailure(PatientIdentityErrors.Otp));
        var token = protector.GenerateResetToken(); var expires = verifiedAt.AddMinutes(AuthenticationOptions.ContinuationLifetimeMinutes);
        c.Verify(ContinuationHash(token), action, verifiedAt, expires);
        return Ok(new { verificationToken = token, expiresOnUtc = expires, nextAction = action == PatientOnboardingAction.Claim ? "ClaimExisting" : action.ToString() });
    }
    private async Task<Result<object>> RegisterAsync(PatientIdentityCommand command, string fingerprint, CancellationToken cancellationToken)
    {
        var p = command.Input;
        var token = InputProof(p);
        var verified = token is not { Length: > 0 and <= 500 } ? null : await store.ContinuationAsync(ContinuationHash(token), cancellationToken);
        if (verified is not null && verified.Purpose != PatientOnboardingPurpose.EmailChange && verified.AllowedAction is { } priorAction && verified.CanUse(priorAction, Now, false) && RegistrationSubjectMatches(verified, p) &&
            (verified.Channel != VerificationChannel.WhatsApp || AuthenticationOptions.MobileEnabled))
        {
            var previous = await store.MutationReplayAsync(verified.Channel, verified.NormalizedEmail, command.IdempotencyKey!, cancellationToken);
            if (previous is not null) return previous.IdempotencyFingerprint == fingerprint
                ? Ok(JsonSerializer.Deserialize<JsonElement>(previous.MutationResponseJson!)) : Conflict("PatientIdentity.IdempotencyKeyReused");
        }
        var proof = await ProofAsync(token, PatientOnboardingAction.RegisterNew, false, cancellationToken);
        if (proof is null)
        {
            var registered = await ProofAsync(token, PatientOnboardingAction.LoginOrRecovery, false, cancellationToken);
            if (registered is not null && RegistrationSubjectMatches(registered, p)) return Conflict("Identity.AlreadyRegistered");
            var conflict = await ProofAsync(token, PatientOnboardingAction.IdentityConflict, false, cancellationToken);
            if (conflict is not null && RegistrationSubjectMatches(conflict, p)) return Conflict("Identity.AlreadyRegistered");
            var claim = await ProofAsync(token, PatientOnboardingAction.Claim, false, cancellationToken);
            if (claim is not null && !RegistrationSubjectMatches(claim, p)) return Conflict("PatientOnboarding.TokenInvalidOrExpired");
            return Conflict(claim is null ? "PatientOnboarding.VerificationRequired" : "Patient.ClaimRequired");
        }
        if (proof.Purpose != PatientOnboardingPurpose.Register || !RegistrationSubjectMatches(proof, p)) return Conflict("PatientOnboarding.TokenInvalidOrExpired");
        if (proof.ConsumedOnUtc is not null) return proof.MutationIdempotencyKey == command.IdempotencyKey && proof.IdempotencyFingerprint == fingerprint && proof.MutationResponseJson is not null
            ? Ok(JsonSerializer.Deserialize<JsonElement>(proof.MutationResponseJson)) : Conflict("PatientOnboarding.TokenInvalidOrExpired");
        if (!ValidProfile(p, Now) || string.IsNullOrWhiteSpace(p.PhoneNumber) || string.IsNullOrWhiteSpace(p.UserName) || p.UserName.Length > 100) return Invalid();
        if (Age(p.DateOfBirth, Now) < 18) return Result<object>.Fail(PatientIdentityErrors.Age("Patient.SelfRegistrationAgeRestricted"));
        if (p.Password is null || p.Password != p.ConfirmPassword || !passwords.IsStrongPassword(p.Password)) return Invalid();
        var email = proof.Channel == VerificationChannel.Email ? proof.NormalizedEmail : null;
        if (email is not null && await store.PatientByEmailAsync(email, cancellationToken) is not null) return Conflict("Patient.ClaimRequired");
        if (await SubjectAccountAsync(proof.Channel, proof.NormalizedEmail, cancellationToken) is not null) return Conflict("Identity.AlreadyRegistered");
        if (await data.UserNameExistsAsync(p.UserName.Trim(), null, cancellationToken)) return Conflict("Identity.UserNameAlreadyExists");
        var role = await data.FindRoleByNameAsync(SystemRoleNames.Patient, cancellationToken); if (role is null) return Conflict("Identity.SecurityDataMissing");
        var id = Guid.NewGuid(); var userId = Guid.NewGuid();
        var image = await SaveAsync(p.ProfileImage, $"Patients/{id}/Profile", cancellationToken);
        var front = await SaveAsync(p.PersonalIdFrontImage, $"Patients/{id}/Verification/Front", cancellationToken);
        var back = await SaveAsync(p.PersonalIdBackImage, $"Patients/{id}/Verification/Back", cancellationToken);
        var patient = Patient.Create(id, p.NameAr, p.NameEn, p.DateOfBirth, p.Gender, p.PhoneNumber, email, image, front, back, DateOnly.FromDateTime(Now));
        var user = ApplicationUser.CreateVerifiedPatient(userId, p.UserName, proof.NormalizedEmail, proof.Channel, p.PhoneNumber,
            await passwords.HashAsync(p.Password, cancellationToken), Now);
        if (patient.IsFailure || user.IsFailure) return Invalid();
        data.Add(patient.Value); data.Add(user.Value); data.Add(new UserRole(Guid.NewGuid(), userId, role.Id));
        data.Add(PatientAccountLink.Create(Guid.NewGuid(), userId, id, PatientAccountLinkSource.SelfRegistration, Now).Value);
        var possible = await store.MatchAsync(new(null, p.PhoneNumber, p.NameAr, p.DateOfBirth, p.Gender), 1, 20, true, cancellationToken);
        await OpenDuplicatesAsync(id, possible.Items, cancellationToken, userId);
        if (!ConsumeProof(proof, PatientOnboardingAction.RegisterNew, fingerprint)) return Conflict("PatientOnboarding.TokenInvalidOrExpired");
        var response = new VerifiedPatientRegistrationResponse(id, userId, EmailEnrollmentRequired: email is null && p.Email is not null);
        proof.CompleteMutation(command.IdempotencyKey!, JsonSerializer.Serialize(response, StoredJson));
        return Ok(response);
    }
    private async Task<Result<object>> FullAsync(PatientIdentityInput p, CancellationToken cancellationToken)
    {
        var channel = p.Channel ?? VerificationChannel.Email;
        var email = PatientIdentityEmail.Normalize(p.Email);
        var accountContact = PhoneNumberPolicy.Normalize(p.PhoneNumber)?.National ?? PhoneNumberPolicy.Normalize(p.PrimaryContactPhoneNumber)?.National;
        var destination = channel == VerificationChannel.Email ? email : PhoneNumberPolicy.Normalize(p.PhoneNumber)?.National;
        if (!ValidProfile(p, Now) || destination is null || accountContact is null ||
            !p.VerifiedInPerson || p.VerificationBasis is not (PatientIdentityVerificationBasis.GovernmentIdSeen or PatientIdentityVerificationBasis.ApprovedAlternateEvidence)) return Invalid();
        if (channel == VerificationChannel.WhatsApp && !AuthenticationOptions.MobileEnabled) return Conflict("Identity.MobileAuthenticationUnavailable");
        if (channel == VerificationChannel.WhatsApp && email is not null) return Conflict("Patient.EmailVerificationRequired");
        if (Age(p.DateOfBirth, Now) < 18) return Result<object>.Fail(PatientIdentityErrors.Age("Patient.FullRegistrationAgeRestricted"));
        if (email is not null && await store.PatientByEmailAsync(email, cancellationToken) is not null) return Conflict("Patient.ClaimRequired");
        var existing = await SubjectAccountAsync(channel, destination, cancellationToken);
        if (existing is not null) return Conflict(existing.UserType == UserType.Patient ? "Identity.AlreadyRegistered" : "Identity.EmailOwnedByAnotherAccount");
        var role = await data.FindRoleByNameAsync(SystemRoleNames.Patient, cancellationToken); if (role is null) return Conflict("Identity.SecurityDataMissing");
        var matches = await store.MatchAsync(new(email, p.PhoneNumber, p.NameAr, p.DateOfBirth, p.Gender, SecondaryPhoneNumber: p.PrimaryContactPhoneNumber), 1, 20, true, cancellationToken);
        if (matches.Total > 0 && (p.MatchReviewOutcome != "DistinctPerson" || string.IsNullOrWhiteSpace(p.MatchReviewReason))) return Conflict("Patient.IdentityConflict");
        var id = Guid.NewGuid(); var userId = Guid.NewGuid();
        if (channel == VerificationChannel.WhatsApp && await store.LiveMobileInvitationAsync(destination, cancellationToken) is not null)
            return Conflict("PatientActivation.PendingAlreadyExists");
        if (!await authenticationDelivery.CanIssueAsync(AuthenticationDeliveryPurpose.ActivationInvitation, channel, destination, userId, Now, cancellationToken))
            return Result<object>.Fail(PatientIdentityErrors.Limited);
        if (p.PrimaryContactLinkedPatientId is { } linked && await data.FindPatientByIdAsync(linked, cancellationToken) is null) return Invalid();
        var contact = CreateContact(p, id); if (contact.IsFailure) return Result<object>.Fail(contact.Errors);
        var patient = Patient.Create(id, p.NameAr, p.NameEn, p.DateOfBirth, p.Gender, p.PhoneNumber, email, await SaveAsync(p.ProfileImage, $"Patients/{id}/Profile", cancellationToken), null, null, DateOnly.FromDateTime(Now));
        if (patient.IsFailure) return Invalid();
        var userName = await InternalUserNameAsync(cancellationToken);
        if (userName is null) return Conflict("Identity.UserNameAlreadyExists");
        patient.Value.StampReceptionRegistration(p.DoctorPracticeId, Actor, Now);
        var user = ApplicationUser.Create(userId, userName, email, accountContact,
            await passwords.HashAsync(protector.GenerateResetToken() + "Aa1!", cancellationToken), UserType.Patient, true, Now, Actor);
        if (user.IsFailure) return Invalid(); user.Value.Deactivate(); data.Add(patient.Value); data.Add(user.Value);
        if (contact.Value is not null) data.Add(contact.Value);
        data.Add(new UserRole(Guid.NewGuid(), userId, role.Id)); data.Add(PatientAccountLink.Create(Guid.NewGuid(), userId, id, PatientAccountLinkSource.ReceptionFullRegistration, Now).Value);
        data.Add(new PatientIdentityAttestation(Guid.NewGuid(), id, p.DoctorPracticeId, Actor, p.VerificationBasis, PatientIdentityAttestationPurpose.NewFullRegistration, Now, null, p.VerificationNote));
        await OpenDuplicatesAsync(id, matches.Items, cancellationToken);
        if (matches.Total > 0) data.Add(new PatientIdentityAttestation(Guid.NewGuid(), id, p.DoctorPracticeId, Actor, p.VerificationBasis,
            PatientIdentityAttestationPurpose.SoftMatchOverride, Now, null, p.MatchReviewReason));
        var invitation = await InviteAsync(PatientActivationPurpose.ReceptionFull, userId, null, destination, cancellationToken,
            channel: channel, requiresOtp: p.Channel is not null);
        return Ok(new ReceptionFullRegistrationResponse(id, userId, "Full", "PendingActivation", PatientIdentityEmail.Mask(email), invitation.ExpiresOnUtc,
            channel, MaskDestination(channel, destination)));
    }
    private async Task<string?> InternalUserNameAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var candidate = "patient-" + Guid.NewGuid().ToString("N");
            if (!await data.UserNameExistsAsync(candidate, null, ct)) return candidate;
        }
        return null;
    }
    private static Result<PatientContact?> CreateContact(PatientIdentityInput p, Guid patientId)
    {
        if (string.IsNullOrWhiteSpace(p.PrimaryContactPhoneNumber)) return !string.IsNullOrWhiteSpace(p.PhoneNumber) ? Result<PatientContact?>.Ok(null) : Result<PatientContact?>.Fail(PatientIdentityErrors.Invalid);
        var c = PatientContact.Create(Guid.NewGuid(), patientId, p.PrimaryContactNameAr ?? "", p.PrimaryContactNameEn, p.PrimaryContactPhoneNumber, p.PrimaryContactRelationshipType, p.PrimaryContactLinkedPatientId, p.PrimaryContactIsPrimary, p.PrimaryContactEmail);
        return c.IsFailure || string.IsNullOrWhiteSpace(p.PhoneNumber) && !p.PrimaryContactIsPrimary ? Result<PatientContact?>.Fail(PatientIdentityErrors.Invalid) : Result<PatientContact?>.Ok(c.Value);
    }
    private async Task<Result<object>> AttestAsync(PatientIdentityInput p, bool claim, CancellationToken cancellationToken)
    {
        var patient = await data.FindPatientByIdAsync(p.PatientId, cancellationToken);
        if (patient is null) return Result<object>.Fail(PatientIdentityErrors.NotFound);
        var channel = p.Channel ?? VerificationChannel.Email;
        var destination = AuthenticationDestination.Normalize(channel, p.Destination ?? p.Email);
        if (!p.VerifiedInPerson || !Enum.IsDefined(p.VerificationBasis) || p.Reason?.Length > 500 || claim &&
            (p.VerificationBasis == PatientIdentityVerificationBasis.PatientProvidedKnownDemographics || string.IsNullOrWhiteSpace(p.Reason) || destination is null ||
                channel == VerificationChannel.WhatsApp && !AuthenticationOptions.MobileEnabled)) return Invalid();
        var attestation = new PatientIdentityAttestation(Guid.NewGuid(), patient.Id, p.DoctorPracticeId, Actor, p.VerificationBasis,
            claim ? PatientIdentityAttestationPurpose.ClaimProof : PatientIdentityAttestationPurpose.ReuseForBooking, Now,
            claim ? Now.AddHours(48) : Now.AddMinutes(Options.PatientReuseAttestationTtlMinutes), p.Reason, claim ? destination : null, channel);
        data.Add(attestation); return Ok(new PatientIdentityAttestationResponse(patient.Id, attestation.Id, attestation.ExpiresOnUtc));
    }
    public async Task OpenDuplicatesAsync(Guid newId, IReadOnlyList<Patient> matches, CancellationToken cancellationToken, Guid? creator = null)
    {
        foreach (var patient in matches.Where(x => x.Id != newId))
        {
            var item = new PatientDuplicateCase(Guid.NewGuid(), newId, patient.Id, PatientDuplicateTrigger.SoftMatch, "PhoneOrDemographics", creator ?? current.UserId, Now);
            if (await store.OpenDuplicateAsync(item.LowerPatientId, item.HigherPatientId, cancellationToken) is null) data.Add(item);
        }
    }
    private async Task<string?> SaveAsync(MediaUpload? upload, string folder, CancellationToken cancellationToken)
    {
        if (upload is null) return null;
        var stored = await media.SaveAsync(upload, new MediaStorageRequest(folder), cancellationToken); compensation.Track(stored.Key); return stored.Key;
    }
    private async Task QueueEmailAsync(string key, string email, EmailTemplateModel model, CancellationToken cancellationToken)
    {
        var content = await emailFactory.CreateAsync(model, cancellationToken);
        await outbox.QueueAsync(new QueueEmailMessage(key, email, content.Subject, content.HtmlBody, content.TextBody), cancellationToken);
    }

    private static string? MaskDestination(VerificationChannel channel, string destination) => channel == VerificationChannel.Email
        ? PatientIdentityEmail.Mask(destination) : PatientIdentityEmail.MaskPhone(destination);

    private async Task<PatientActivationInvitation> InviteAsync(PatientActivationPurpose purpose, Guid? userId, Guid? claimId, string destination,
        CancellationToken cancellationToken, int sendCount = 1, VerificationChannel channel = VerificationChannel.Email, bool requiresOtp = false)
    {
        var token = protector.GenerateResetToken();
        var now = Now;
        var invitation = new PatientActivationInvitation(Guid.NewGuid(), purpose, userId, claimId, destination, InvitationHash(token),
            now, now.AddHours(Options.ActivationInvitationTtlHours), sendCount, channel, requiresOtp);
        data.Add(invitation);
        await authenticationDelivery.QueueAsync(AuthenticationDeliveryPurpose.ActivationInvitation, invitation.Id, channel, destination,
            userId, token, invitation.ExpiresOnUtc, new PatientAccountActivationEmail(token, Options.ActivationInvitationTtlHours), cancellationToken);
        return invitation;
    }
}

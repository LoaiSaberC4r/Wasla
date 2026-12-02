using BuildingBlock.Domain.EntitiesHelper;

namespace Wasla.Domain.Security;

public enum PatientCredentialChangeStage { ConfirmExisting = 1, AwaitNewChallenge = 2, VerifyNew = 3, Ready = 4, Completed = 5, Cancelled = 6 }

public sealed class PatientCredentialChange : Entity<Guid>
{
    private PatientCredentialChange() { }

    public PatientCredentialChange(Guid id, Guid accountId, VerificationChannel trustedChannel, string trustedDestination,
        VerificationChannel targetChannel, string? targetDestination, bool enrollLegacyEmail, string accountBinding,
        DateTime now, DateTime expires) : base(id)
    {
        AccountId = accountId;
        TrustedChannel = trustedChannel;
        TrustedDestination = trustedDestination;
        TargetChannel = targetChannel;
        TargetDestination = targetDestination;
        EnrollLegacyEmail = enrollLegacyEmail;
        AccountBinding = accountBinding;
        CreatedOnUtc = now;
        ExpiresOnUtc = expires;
    }

    public Guid AccountId { get; private set; }
    public VerificationChannel TrustedChannel { get; private set; }
    public string TrustedDestination { get; private set; } = "";
    public VerificationChannel TargetChannel { get; private set; }
    public string? TargetDestination { get; private set; }
    public bool EnrollLegacyEmail { get; private set; }
    public string AccountBinding { get; private set; } = "";
    public DateTime CreatedOnUtc { get; private set; }
    public DateTime ExpiresOnUtc { get; private set; }
    public PatientCredentialChangeStage Stage { get; private set; } = PatientCredentialChangeStage.ConfirmExisting;
    public Guid? ChallengeId { get; private set; }
    public string? OtpHash { get; private set; }
    public DateTime? OtpExpiresOnUtc { get; private set; }
    public int Attempts { get; private set; }
    public string? CompletionKey { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
    public bool NeedsNewProof => TargetDestination is not null &&
        (TrustedChannel != TargetChannel || TrustedDestination != TargetDestination);

    public bool IsOpen(DateTime now) => now < ExpiresOnUtc && Stage is not (PatientCredentialChangeStage.Completed or PatientCredentialChangeStage.Cancelled);

    public void Issue(Guid challengeId, string hash, DateTime expires, DateTime now, bool existing)
    {
        if (!IsOpen(now) || expires > ExpiresOnUtc || expires <= now ||
            (existing ? Stage != PatientCredentialChangeStage.ConfirmExisting : Stage is not (PatientCredentialChangeStage.AwaitNewChallenge or PatientCredentialChangeStage.VerifyNew)))
            throw new InvalidOperationException("Credential change cannot issue this challenge.");
        ChallengeId = challengeId;
        OtpHash = hash;
        OtpExpiresOnUtc = expires;
        Attempts = 0;
        if (!existing) Stage = PatientCredentialChangeStage.VerifyNew;
    }

    public bool CanVerify(Guid? challengeId, bool existing, DateTime now, int maxAttempts) => IsOpen(now) &&
        Stage == (existing ? PatientCredentialChangeStage.ConfirmExisting : PatientCredentialChangeStage.VerifyNew) &&
        ChallengeId.HasValue && ChallengeId == challengeId && OtpHash is not null && OtpExpiresOnUtc > now && Attempts < maxAttempts;

    public void RejectOtp() => Attempts++;

    public void Confirm(bool existing)
    {
        Stage = existing && NeedsNewProof ? PatientCredentialChangeStage.AwaitNewChallenge : PatientCredentialChangeStage.Ready;
        ClearOtp();
    }

    public void Complete(string key)
    {
        if (Stage != PatientCredentialChangeStage.Ready) throw new InvalidOperationException("Credential proofs are incomplete.");
        CompletionKey = key;
        Stage = PatientCredentialChangeStage.Completed;
    }

    public void Cancel()
    {
        if (Stage == PatientCredentialChangeStage.Completed) return;
        Stage = PatientCredentialChangeStage.Cancelled;
        ClearOtp();
    }

    private void ClearOtp()
    {
        ChallengeId = null;
        OtpHash = null;
        OtpExpiresOnUtc = null;
    }
}

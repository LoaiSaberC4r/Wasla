using BuildingBlock.Domain.EntitiesHelper;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;

namespace Wasla.Domain.Security;

public enum AccountRecoveryStatus
{
    PendingReview = 1, ModificationRequested = 2, ApprovedPendingVerification = 3,
    Completed = 4, Rejected = 5, Expired = 6, Cancelled = 7
}

public sealed class AccountRecoveryRequest : AggregateRoot<Guid>
{
    private AccountRecoveryRequest() { }

    public AccountRecoveryRequest(Guid id, Guid sourceChallengeId, string mobile, string trackingHash, string idempotencyKey,
        string fingerprint, string name, DateOnly birthDate, Gender gender, DateTime now, DateTime expires) : base(id)
    {
        SourceChallengeId = sourceChallengeId;
        ReplacementMobile = PhoneNumberPolicy.Normalize(mobile)?.National ?? throw new ArgumentException("Invalid recovery destination.", nameof(mobile));
        TrackingHash = trackingHash;
        SubmissionKey = idempotencyKey;
        SubmissionFingerprint = fingerprint;
        ApplicantName = name;
        ApplicantDateOfBirth = birthDate;
        ApplicantGender = gender;
        CreatedOnUtc = LastActivityOnUtc = now;
        ExpiresOnUtc = expires;
    }

    public Guid SourceChallengeId { get; private set; }
    public string ReplacementMobile { get; private set; } = "";
    public string TrackingHash { get; private set; } = "";
    public string SubmissionKey { get; private set; } = "";
    public string SubmissionFingerprint { get; private set; } = "";
    public string ApplicantName { get; private set; } = "";
    public DateOnly ApplicantDateOfBirth { get; private set; }
    public Gender ApplicantGender { get; private set; }
    public Guid? AccountId { get; private set; }
    public Guid? PatientId { get; private set; }
    public Guid? AccountLinkId { get; private set; }
    public string? AccountBinding { get; private set; }
    public AccountRecoveryStatus Status { get; private set; } = AccountRecoveryStatus.PendingReview;
    public int EvidenceRevision { get; private set; } = 1;
    public DateTime CreatedOnUtc { get; private set; }
    public DateTime LastActivityOnUtc { get; private set; }
    public DateTime ExpiresOnUtc { get; private set; }
    public Guid? ReviewedBy { get; private set; }
    public DateTime? ReviewedOnUtc { get; private set; }
    public string? ReviewReason { get; private set; }
    public string? ResubmissionKey { get; private set; }
    public string? ResubmissionFingerprint { get; private set; }
    public DateTime? ClosedOnUtc { get; private set; }
    public string? CompletionKey { get; private set; }
    public string? CompletionFingerprint { get; private set; }
    public string? RetiredAccountEmail { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public bool IsOpen(DateTime now) => now < ExpiresOnUtc && Status is AccountRecoveryStatus.PendingReview or
        AccountRecoveryStatus.ModificationRequested or AccountRecoveryStatus.ApprovedPendingVerification;

    public void BindTarget(Guid account, Guid patient, Guid link, string binding)
    {
        if (Status != AccountRecoveryStatus.PendingReview) throw new InvalidOperationException("Recovery target cannot change in this state.");
        AccountId = account;
        PatientId = patient;
        AccountLinkId = link;
        AccountBinding = binding;
    }

    public void Review(AccountRecoveryStatus decision, Guid reviewer, string reason, DateTime now, DateTime? completionExpires = null)
    {
        if (Status != AccountRecoveryStatus.PendingReview || !IsOpen(now) || string.IsNullOrWhiteSpace(reason) ||
            decision is not (AccountRecoveryStatus.ModificationRequested or AccountRecoveryStatus.Rejected or AccountRecoveryStatus.ApprovedPendingVerification) ||
            decision == AccountRecoveryStatus.ApprovedPendingVerification && (AccountId is null || completionExpires is null || completionExpires <= now))
            throw new InvalidOperationException("Invalid recovery decision.");
        Status = decision;
        ReviewedBy = reviewer;
        ReviewedOnUtc = LastActivityOnUtc = now;
        ReviewReason = reason.Trim();
        if (decision == AccountRecoveryStatus.Rejected) ClosedOnUtc = now;
        if (completionExpires is { } expires) ExpiresOnUtc = expires;
    }

    public void Resubmit(string key, string fingerprint, string name, DateOnly dob, Gender gender, DateTime now)
    {
        if (Status != AccountRecoveryStatus.ModificationRequested || !IsOpen(now)) throw new InvalidOperationException("Cannot resubmit this recovery request.");
        EvidenceRevision++;
        ApplicantName = name;
        ApplicantDateOfBirth = dob;
        ApplicantGender = gender;
        Status = AccountRecoveryStatus.PendingReview;
        ResubmissionKey = key;
        ResubmissionFingerprint = fingerprint;
        LastActivityOnUtc = now;
        AccountId = PatientId = AccountLinkId = null;
        AccountBinding = null;
    }

    public void Complete(string key, string fingerprint, string? historicalEmail, DateTime now)
    {
        if (Status != AccountRecoveryStatus.ApprovedPendingVerification || !IsOpen(now)) throw new InvalidOperationException("Cannot complete this recovery request.");
        CompletionKey = key;
        CompletionFingerprint = fingerprint;
        RetiredAccountEmail = historicalEmail;
        Status = AccountRecoveryStatus.Completed;
        ClosedOnUtc = LastActivityOnUtc = now;
    }

    public void Close(DateTime now, bool cancel)
    {
        if (ClosedOnUtc is not null || !cancel && ExpiresOnUtc > now) throw new InvalidOperationException("Recovery cannot close in this state.");
        Status = cancel ? AccountRecoveryStatus.Cancelled : AccountRecoveryStatus.Expired;
        ClosedOnUtc = LastActivityOnUtc = now;
    }
}

public sealed class AccountRecoveryEvidence : Entity<Guid>
{
    private AccountRecoveryEvidence() { }

    public AccountRecoveryEvidence(Guid id, Guid requestId, int revision, PatientClaimEvidenceType type, string privateKey,
        string contentType, long size, string fingerprint, DateTime now) : base(id)
    {
        RequestId = requestId;
        Revision = revision;
        Type = type;
        PrivateMediaKey = privateKey;
        ContentType = contentType;
        Size = size;
        Fingerprint = fingerprint;
        UploadedOnUtc = now;
    }

    public Guid RequestId { get; private set; }
    public int Revision { get; private set; }
    public PatientClaimEvidenceType Type { get; private set; }
    public string PrivateMediaKey { get; private set; } = "";
    public string ContentType { get; private set; } = "";
    public long Size { get; private set; }
    public string Fingerprint { get; private set; } = "";
    public DateTime UploadedOnUtc { get; private set; }
}

public sealed class AccountRecoveryHistory : Entity<Guid>
{
    private AccountRecoveryHistory() { }

    public AccountRecoveryHistory(Guid id, Guid requestId, int revision, AccountRecoveryStatus? from, AccountRecoveryStatus to,
        Guid? actor, DateTime now, string? reason = null, string? reviewedEvidence = null) : base(id)
    {
        RequestId = requestId;
        Revision = revision;
        From = from;
        To = to;
        ActorId = actor;
        OccurredOnUtc = now;
        Reason = reason;
        ReviewedEvidence = reviewedEvidence;
    }

    public Guid RequestId { get; private set; }
    public int Revision { get; private set; }
    public AccountRecoveryStatus? From { get; private set; }
    public AccountRecoveryStatus To { get; private set; }
    public Guid? ActorId { get; private set; }
    public DateTime OccurredOnUtc { get; private set; }
    public string? Reason { get; private set; }
    public string? ReviewedEvidence { get; private set; }
}

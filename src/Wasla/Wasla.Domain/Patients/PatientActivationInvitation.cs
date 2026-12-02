using BuildingBlock.Domain.EntitiesHelper;
using BuildingBlock.Domain.Primitive;
using Wasla.Domain.Security;
namespace Wasla.Domain.Patients;
public enum PatientActivationPurpose { ReceptionFull = 1, ApprovedClaim = 2 }
public sealed class PatientActivationInvitation : Entity<Guid>
{
    private PatientActivationInvitation() { }
    public PatientActivationInvitation(Guid id, PatientActivationPurpose purpose, Guid? userId, Guid? claimId,
        string email, string hash, DateTime now, DateTime expires, int sendCount = 1,
        VerificationChannel channel = VerificationChannel.Email, bool requiresOtp = false) : base(id)
    {
        var destination = PatientClaimRequest.ClaimDestination(channel, email);
        if (id == Guid.Empty || expires <= now || string.IsNullOrEmpty(hash) || destination is null ||
            purpose == PatientActivationPurpose.ReceptionFull && (userId is null || claimId is not null) ||
            purpose == PatientActivationPurpose.ApprovedClaim && (claimId is null || userId is not null) || !Enum.IsDefined(purpose)) throw new ArgumentException("Invalid invitation.");
        Purpose = purpose; ApplicationUserId = userId; ClaimRequestId = claimId; NormalizedEmail = destination;
        Channel = channel; RequiresOtp = requiresOtp || channel == VerificationChannel.WhatsApp;
        TokenHash = hash; CreatedOnUtc = now; ExpiresOnUtc = expires; SendCount = sendCount;
    }
    public PatientActivationPurpose Purpose { get; private set; }
    public Guid? ApplicationUserId { get; private set; }
    public Guid? ClaimRequestId { get; private set; }
    public string NormalizedEmail { get; private set; } = string.Empty;
    public VerificationChannel Channel { get; private set; } = VerificationChannel.Email;
    public bool RequiresOtp { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public DateTime CreatedOnUtc { get; private set; }
    public DateTime ExpiresOnUtc { get; private set; }
    public DateTime? ConsumedOnUtc { get; private set; }
    public DateTime? RevokedOnUtc { get; private set; }
    public int SendCount { get; private set; }
    public string? ResendIdempotencyKey { get; private set; }
    public string? CompletionKey { get; private set; }
    public string? CompletionFingerprint { get; private set; }
    public Guid? CompletedPatientId { get; private set; }
    public Guid? CompletedAccountId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
    public bool CanActivate(DateTime now) => now < ExpiresOnUtc && ConsumedOnUtc is null && RevokedOnUtc is null;
    public void StampResend(string key) => ResendIdempotencyKey = key;
    public void Revoke(DateTime now) { if (ConsumedOnUtc is null) RevokedOnUtc ??= now; }
    public void Consume(DateTime now, string? key = null, string? fingerprint = null, Guid? patientId = null, Guid? accountId = null)
    {
        if (!CanActivate(now)) throw new InvalidOperationException("Invitation cannot be consumed.");
        ConsumedOnUtc = now;
        CompletionKey = key;
        CompletionFingerprint = fingerprint;
        CompletedPatientId = patientId;
        CompletedAccountId = accountId;
    }
}

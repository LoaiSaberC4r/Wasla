using Wasla.Application.Security;
using Wasla.Domain.Security;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;

public enum AuthenticationDeliveryStatus { Pending = 1, Processing = 2, Accepted = 3, Failed = 4, Unknown = 5, Suppressed = 6 }

public sealed class AuthenticationDeliveryMessage
{
    public Guid Id { get; init; }
    public Guid SourceId { get; init; }
    public Guid? AccountId { get; init; }
    public AuthenticationDeliveryPurpose Purpose { get; init; }
    public VerificationChannel Channel { get; init; }
    public string Destination { get; init; } = "";
    public string ClientKey { get; init; } = "";
    public string? ProtectedPayload { get; set; }
    public DateTime CreatedOnUtc { get; init; }
    public DateTime ExpiresOnUtc { get; init; }
    public DateTime? DueOnUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTime? SubmissionStartedOnUtc { get; set; }
    public DateTime? ProcessedOnUtc { get; set; }
    public int Attempts { get; set; }
    public int ReadinessDeferrals { get; set; }
    public AuthenticationDeliveryStatus Status { get; set; }
    public string? ProviderMessageId { get; set; }
}

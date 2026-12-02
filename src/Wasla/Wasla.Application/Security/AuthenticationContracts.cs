using Wasla.Domain.Common;

namespace Wasla.Application.Security;

public sealed record AccessTokenDescriptor(
    Guid ApplicationUserId,
    string UserName,
    string? Email,
    UserType UserType,
    IReadOnlyCollection<string> Roles,
    IReadOnlyCollection<string> Permissions,
    bool PasswordChangeRequired,
    Guid? DoctorId,
    Guid? PatientId);

public sealed record GeneratedAccessToken(string AccessToken, DateTime ExpiresOnUtc);

public interface IAccessTokenService
{
    GeneratedAccessToken Create(AccessTokenDescriptor descriptor);
}

public interface IPasswordResetProtector
{
    string GenerateOtp(int length);
    string GenerateResetToken();
    string HashOtp(string otp);
    string HashResetToken(string resetToken);
    bool VerifyOtp(string otp, string hash);
    bool VerifyResetToken(string resetToken, string hash);
}

public sealed class PasswordResetOptions
{
    public const string SectionName = "PasswordReset";
    public int OtpLength { get; set; } = 6;
    public int OtpExpirationMinutes { get; set; } = 5;
    public int MaximumVerificationAttempts { get; set; } = 5;
    public int ResendCooldownSeconds { get; set; } = 60;
    public int ResetTokenExpirationMinutes { get; set; } = 10;
    public string HmacSecret { get; set; } = string.Empty;
}

public sealed class PatientAuthenticationOptions
{
    public const string SectionName = "PatientAuthentication";
    public bool MobileEnabled { get; set; }
    public bool WhatsAppDeliveryEnabled { get; set; }
    public int OtpLength { get; set; } = 6;
    public int OtpLifetimeMinutes { get; set; } = 10;
    public int MaximumAttempts { get; set; } = 5;
    public int ResendCooldownSeconds { get; set; } = 60;
    public int DestinationRequestsPerHour { get; set; } = 5;
    public int AccountRequestsPerHour { get; set; } = 10;
    public int IpRequestsPerHour { get; set; } = 120;
    public int ContinuationLifetimeMinutes { get; set; } = 30;
    public int CredentialChangeLifetimeMinutes { get; set; } = 30;
    public int DeliveryPollingSeconds { get; set; } = 5;
    public int DeliveryBatchSize { get; set; } = 20;
    public int DeliveryRetrySeconds { get; set; } = 30;
    public int DeliveryMaxAttempts { get; set; } = 3;
    public int DeliveryMaxReadinessDeferrals { get; set; } = 8;
    public int RecoveryReviewLifetimeDays { get; set; } = 30;
    public int RecoveryCompletionLifetimeHours { get; set; } = 48;

    public bool IsValid() => OtpLength is >= 6 and <= 9 && OtpLifetimeMinutes is >= 1 and <= 30 &&
        MaximumAttempts is >= 1 and <= 10 && ResendCooldownSeconds is >= 15 and <= 600 &&
        DestinationRequestsPerHour is >= 1 and <= 20 && AccountRequestsPerHour is >= 1 and <= 30 &&
        IpRequestsPerHour is >= 1 and <= 1000 && ContinuationLifetimeMinutes is >= 1 and <= 60 &&
        CredentialChangeLifetimeMinutes is >= 1 and <= 60 && DeliveryPollingSeconds is >= 1 and <= 300 &&
        DeliveryBatchSize is >= 1 and <= 100 && DeliveryRetrySeconds is >= 5 and <= 300 && DeliveryMaxAttempts is >= 1 and <= 5 &&
        DeliveryMaxReadinessDeferrals is >= 1 and <= 20 &&
        RecoveryReviewLifetimeDays is >= 1 and <= 90 && RecoveryCompletionLifetimeHours is >= 1 and <= 72;
}


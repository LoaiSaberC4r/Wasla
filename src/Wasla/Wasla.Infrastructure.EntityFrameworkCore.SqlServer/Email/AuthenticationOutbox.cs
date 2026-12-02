using System.Text.Json;
using BuildingBlock.Application.Time;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Security;
using Wasla.Domain.Security;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;

internal sealed class AuthenticationOutbox(WaslaDbContext db, IDateTimeProvider clock,
    IOptionsMonitor<PatientAuthenticationOptions> options, IPasswordResetProtector hmac,
    IHttpContextAccessor http, IDataProtectionProvider protection, IEmailNotificationFactory emails)
    : IAuthenticationMessageDelivery
{
    private string ClientKey => hmac.HashResetToken("patient-authentication:client:" +
        (http.HttpContext?.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown"));

    public async Task<bool> CanIssueAsync(AuthenticationDeliveryPurpose purpose, VerificationChannel channel, string destination, Guid? accountId,
        DateTime now, CancellationToken ct)
    {
        var limits = options.CurrentValue;
        if (channel == VerificationChannel.WhatsApp && (!limits.MobileEnabled || !limits.WhatsAppDeliveryEnabled)) return false;
        var recent = db.AuthenticationDeliveries.Where(m => m.CreatedOnUtc > now.AddHours(-1) &&
            m.Purpose != AuthenticationDeliveryPurpose.SecurityNotice && m.Purpose != AuthenticationDeliveryPurpose.RecoveryNotice);
        var byDestination = recent.Where(m => m.Channel == channel && m.Destination == destination);
        var cutoff = now.AddSeconds(-limits.ResendCooldownSeconds);
        var clientKey = ClientKey;
        return !await byDestination.AnyAsync(m => m.Purpose == purpose && m.CreatedOnUtc > cutoff, ct) &&
            await byDestination.CountAsync(ct) < limits.DestinationRequestsPerHour &&
            (accountId is null || await recent.CountAsync(m => m.AccountId == accountId, ct) < limits.AccountRequestsPerHour) &&
            await recent.CountAsync(m => m.ClientKey == clientKey, ct) < limits.IpRequestsPerHour;
    }

    public async Task QueueAsync(AuthenticationDeliveryPurpose purpose, Guid sourceId, VerificationChannel channel,
        string destination, Guid? accountId, string secret, DateTime expires, EmailTemplateModel? email, CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (AuthenticationDestination.Normalize(channel, destination) != destination || expires <= now || !Enum.IsDefined(purpose))
            throw new InvalidOperationException("Invalid authentication delivery binding.");
        var message = new AuthenticationDeliveryMessage
        {
            Id = Guid.NewGuid(), SourceId = sourceId, AccountId = accountId, Channel = channel, Purpose = purpose,
            Destination = destination, ClientKey = ClientKey, ExpiresOnUtc = expires, CreatedOnUtc = now,
            DueOnUtc = now, Status = AuthenticationDeliveryStatus.Pending
        };
        const string notice = "Your Wasla account sign-in methods changed. Contact Wasla support if you did not make this change.";
        var payload = purpose is AuthenticationDeliveryPurpose.SecurityNotice or AuthenticationDeliveryPurpose.RecoveryNotice
            ? new EmailNotificationContent("Wasla account security update", $"<p>{notice}</p>", notice)
            : channel == VerificationChannel.Email
                ? await emails.CreateAsync(email ?? throw new InvalidOperationException("Missing authentication email template."), ct)
                : new EmailNotificationContent("", "", WhatsAppText(purpose, secret));
        message.ProtectedPayload = PayloadProtector(protection, message).Protect(JsonSerializer.Serialize(payload));
        db.AuthenticationDeliveries.Add(message);
    }

    internal static IDataProtector PayloadProtector(IDataProtectionProvider protection, AuthenticationDeliveryMessage message) =>
        protection.CreateProtector("Wasla.AuthenticationDelivery.v1", message.Id.ToString("N"), message.SourceId.ToString("N"),
            message.AccountId?.ToString("N") ?? "anonymous", message.Channel.ToString(), message.Purpose.ToString(), message.Destination);

    private static string WhatsAppText(AuthenticationDeliveryPurpose purpose, string secret) => purpose switch
    {
        AuthenticationDeliveryPurpose.ActivationInvitation => $"Wasla account activation invitation: {secret}. Keep this invitation private.",
        _ => $"Your Wasla {PurposeText(purpose)} code is {secret}. Do not share this code."
    };

    private static string PurposeText(AuthenticationDeliveryPurpose purpose) => purpose switch
    {
        AuthenticationDeliveryPurpose.Registration => "registration",
        AuthenticationDeliveryPurpose.Claim or AuthenticationDeliveryPurpose.ClaimAccess => "patient claim verification",
        AuthenticationDeliveryPurpose.PasswordReset => "password reset",
        AuthenticationDeliveryPurpose.ActivationVerification => "account activation",
        AuthenticationDeliveryPurpose.ConfirmCredential => "sign-in method confirmation",
        AuthenticationDeliveryPurpose.VerifyNewCredential => "new sign-in method verification",
        AuthenticationDeliveryPurpose.RecoveryIntake => "account recovery request",
        AuthenticationDeliveryPurpose.RecoveryCompletion => "account recovery completion",
        _ => throw new InvalidOperationException("Unsupported WhatsApp authentication message.")
    };
}

using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Encryption;
using BuildingBlock.Application.Abstraction.Persistence;
using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using FluentValidation;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Persistence;
using Wasla.Application.Security;
using Wasla.Domain.Archives;
using Wasla.Domain.Resources;
using Wasla.Domain.Security;
using Wasla.Domain.Common;

namespace Wasla.Application.Features.Auth;

public sealed record RequestPasswordResetOtpCommand(string? Email = null, VerificationChannel? Channel = null, string? Destination = null)
    : ICommand<PasswordResetRequestResponse>, ITransactionalCommand<WaslaWritePersistence>;

public sealed record PasswordResetRequestResponse(Guid RequestId, string Message);

public sealed record VerifyPasswordResetOtpCommand(Guid RequestId, string Otp)
    : ICommand<VerifyPasswordResetOtpResponse>, ITransactionalCommand<WaslaWritePersistence>;

public sealed record VerifyPasswordResetOtpResponse(Guid RequestId, string ResetToken, DateTime ExpiresOnUtc,
    [property: System.Text.Json.Serialization.JsonIgnore] Error? Rejection = null);

public sealed record ResetPasswordCommand(
    Guid RequestId,
    string ResetToken,
    string NewPassword,
    string ConfirmPassword)
    : ICommand, ITransactionalCommand<WaslaWritePersistence>;

internal sealed class RequestPasswordResetOtpCommandValidator : AbstractValidator<RequestPasswordResetOtpCommand>
{
    public RequestPasswordResetOtpCommandValidator()
    {
        RuleFor(command => command).Must(command =>
            (command.Email is null || command.Destination is null && command.Channel is null or VerificationChannel.Email) &&
            AuthenticationDestination.Normalize(command.Channel ?? VerificationChannel.Email, command.Destination ?? command.Email) is not null)
            .WithMessage(ErrorMessage.EmailInvalid);
    }
}

internal sealed class VerifyPasswordResetOtpCommandValidator : AbstractValidator<VerifyPasswordResetOtpCommand>
{
    public VerifyPasswordResetOtpCommandValidator()
    {
        RuleFor(command => command.RequestId).NotEmpty();
        RuleFor(command => command.Otp).NotEmpty().MaximumLength(32);
    }
}

internal sealed class ResetPasswordCommandValidator : AbstractValidator<ResetPasswordCommand>
{
    public ResetPasswordCommandValidator()
    {
        RuleFor(command => command.RequestId).NotEmpty();
        RuleFor(command => command.ResetToken).NotEmpty().MaximumLength(500);
        RuleFor(command => command.NewPassword).NotEmpty().WithMessage(ErrorMessage.PasswordRequired);
        RuleFor(command => command.ConfirmPassword)
            .Equal(command => command.NewPassword)
            .WithMessage(ErrorMessage.PasswordConfirmationMismatch);
    }
}

internal sealed class RequestPasswordResetOtpCommandHandler(
    IWaslaDataStore dataStore,
    IPasswordResetProtector protector,
    IAuthenticationMessageDelivery delivery,
    IPatientIdentityStore identities,
    IDateTimeProvider clock,
    IOptionsMonitor<PatientAuthenticationOptions> options,
    IOptions<PasswordResetOptions> resetOptions)
    : ICommandHandler<RequestPasswordResetOtpCommand, PasswordResetRequestResponse>
{
    public async Task<Result<PasswordResetRequestResponse>> Handle(
        RequestPasswordResetOtpCommand request,
        CancellationToken cancellationToken)
    {
        var opaqueRequestId = Guid.NewGuid();
        var channel = request.Channel ?? VerificationChannel.Email;
        var destination = AuthenticationDestination.Normalize(channel, request.Destination ?? request.Email);
        if (destination is null || channel == VerificationChannel.WhatsApp && !options.CurrentValue.MobileEnabled) return Accepted(opaqueRequestId);
        await identities.LockAsync(cancellationToken);
        var user = channel == VerificationChannel.Email ? await dataStore.FindUserByEmailAsync(destination, cancellationToken)
            : await dataStore.FindPatientUserByVerifiedMobileAsync(destination, cancellationToken);
        var now = clock.UtcNow;
        const AuthenticationDeliveryPurpose purpose = AuthenticationDeliveryPurpose.PasswordReset;
        if (user is null || AuthenticationProofBinding.ResetDestination(user, channel) != destination ||
            !await delivery.CanIssueAsync(purpose, channel, destination, user.Id, now, cancellationToken))
        {
            return Accepted(opaqueRequestId);
        }

        var outstanding = await dataStore.ListActiveChallengesAsync(user.Id, cancellationToken);
        foreach (var active in outstanding)
        {
            var invalidation = active.Invalidate(now);
            if (invalidation.IsFailure)
            {
                return Result<PasswordResetRequestResponse>.Fail(invalidation.Errors);
            }
        }
        if (outstanding.Count > 0) await dataStore.SaveChangesAsync(cancellationToken);

        var settings = options.CurrentValue;
        var otpLength = user.UserType == UserType.Patient ? settings.OtpLength : resetOptions.Value.OtpLength;
        var ttl = user.UserType == UserType.Patient ? settings.OtpLifetimeMinutes : resetOptions.Value.OtpExpirationMinutes;
        var otp = protector.GenerateOtp(otpLength);
        var expires = now.AddMinutes(ttl);
        var binding = AuthenticationProofBinding.Account(protector, user);
        var challengeResult = PasswordResetChallenge.Create(
            opaqueRequestId,
            user.Id,
            protector.HashOtp(AuthenticationProofBinding.ResetOtp(opaqueRequestId, user.Id, channel, destination, binding, now, expires, otp)),
            now,
            expires, channel, destination, binding);
        if (challengeResult.IsFailure)
        {
            return Result<PasswordResetRequestResponse>.Fail(challengeResult.Errors);
        }

        dataStore.Add(challengeResult.Value);
        await delivery.QueueAsync(purpose, opaqueRequestId, channel, destination, user.Id, otp, expires,
            new PasswordResetOtpEmail(otp, ttl), cancellationToken);
        await dataStore.SaveChangesAsync(cancellationToken);
        return Accepted(opaqueRequestId);
    }

    private static Result<PasswordResetRequestResponse> Accepted(Guid requestId)
        => Result<PasswordResetRequestResponse>.Ok(new PasswordResetRequestResponse(
            requestId,
            ErrorMessage.PasswordResetRequestAccepted));
}

internal sealed class VerifyPasswordResetOtpCommandHandler(
    IWaslaDataStore dataStore,
    IPasswordResetProtector protector,
    IDateTimeProvider clock,
    IOptions<PasswordResetOptions> resetOptions,
    IOptionsMonitor<PatientAuthenticationOptions> options,
    IPatientIdentityStore identities)
    : ICommandHandler<VerifyPasswordResetOtpCommand, VerifyPasswordResetOtpResponse>
{
    public async Task<Result<VerifyPasswordResetOtpResponse>> Handle(
        VerifyPasswordResetOtpCommand request,
        CancellationToken cancellationToken)
    {
        await identities.LockAsync(cancellationToken);
        var challenge = await dataStore.FindChallengeAsync(request.RequestId, cancellationToken);
        if (challenge is null)
        {
            return Result<VerifyPasswordResetOtpResponse>.Fail(PasswordResetErrors.OtpInvalid);
        }

        var user = await dataStore.FindUserByIdAsync(challenge.ApplicationUserId, cancellationToken);
        if (challenge.Channel == VerificationChannel.WhatsApp && !options.CurrentValue.MobileEnabled ||
            !AuthenticationProofBinding.MatchesReset(protector, challenge, user))
            return Result<VerifyPasswordResetOtpResponse>.Fail(PasswordResetErrors.OtpInvalid);
        var attempts = user?.UserType == UserType.Patient ? options.CurrentValue.MaximumAttempts : resetOptions.Value.MaximumVerificationAttempts;
        var now = clock.UtcNow;
        if (!challenge.CanVerify(now, attempts)) return Result<VerifyPasswordResetOtpResponse>.Fail(PasswordResetErrors.OtpInvalid);

        if (!request.Otp.All(char.IsAsciiDigit) || !protector.VerifyOtp(AuthenticationProofBinding.ResetOtp(challenge, request.Otp), challenge.OtpHash))
        {
            _ = challenge.RegisterFailedAttempt(now, attempts);
            await dataStore.SaveChangesAsync(cancellationToken);
            // Externally, an exhausted challenge has the same outcome as an opaque receipt with no eligible account.
            return Result<VerifyPasswordResetOtpResponse>.Ok(new(challenge.Id, string.Empty, now, PasswordResetErrors.OtpInvalid));
        }

        var verified = challenge.Verify(now, attempts);
        if (verified.IsFailure)
        {
            return Result<VerifyPasswordResetOtpResponse>.Fail(verified.Errors);
        }

        var resetToken = protector.GenerateResetToken();
        var expiresOnUtc = now.AddMinutes(resetOptions.Value.ResetTokenExpirationMinutes);
        var issued = challenge.IssueResetToken(
            protector.HashResetToken(AuthenticationProofBinding.ResetToken(challenge.Id, resetToken)),
            expiresOnUtc,
            now);
        if (issued.IsFailure)
        {
            return Result<VerifyPasswordResetOtpResponse>.Fail(issued.Errors);
        }
        await dataStore.SaveChangesAsync(cancellationToken);
        return Result<VerifyPasswordResetOtpResponse>.Ok(new VerifyPasswordResetOtpResponse(
            challenge.Id,
            resetToken,
            expiresOnUtc));
    }
}

internal sealed class ResetPasswordCommandHandler(
    IWaslaDataStore dataStore,
    IPasswordResetProtector protector,
    IPasswordService passwordService,
    IDateTimeProvider clock,
    IPatientIdentityStore identities,
    IOptionsMonitor<PatientAuthenticationOptions> options)
    : ICommandHandler<ResetPasswordCommand>
{
    public async Task<Result> Handle(ResetPasswordCommand request, CancellationToken cancellationToken)
    {
        await identities.LockAsync(cancellationToken);
        var challenge = await dataStore.FindChallengeAsync(request.RequestId, cancellationToken);
        if (challenge is null || challenge.ResetTokenHash is null)
        {
            return Result.Fail(PasswordResetErrors.ResetTokenInvalid);
        }

        var now = clock.UtcNow;
        if (challenge.ResetTokenExpiresOnUtc <= now)
        {
            return Result.Fail(PasswordResetErrors.ResetTokenExpired);
        }

        if (!challenge.CanReset(now) ||
            !protector.VerifyResetToken(AuthenticationProofBinding.ResetToken(challenge.Id, request.ResetToken), challenge.ResetTokenHash))
        {
            return Result.Fail(PasswordResetErrors.ResetTokenInvalid);
        }

        var user = await dataStore.FindUserByIdAsync(challenge.ApplicationUserId, cancellationToken);
        if (user is null || challenge.Channel == VerificationChannel.WhatsApp && !options.CurrentValue.MobileEnabled ||
            !AuthenticationProofBinding.MatchesReset(protector, challenge, user))
        {
            return Result.Fail(PasswordResetErrors.ResetTokenInvalid);
        }

        if (!passwordService.IsStrongPassword(request.NewPassword))
        {
            return Result.Fail(AuthErrors.PasswordInvalid);
        }

        if (await passwordService.VerifyAsync(request.NewPassword, user.PasswordHash, cancellationToken))
        {
            return Result.Fail(AuthErrors.PasswordMustBeDifferent);
        }

        var passwordHash = await passwordService.HashAsync(request.NewPassword, cancellationToken);
        now = clock.UtcNow;
        if (!challenge.CanReset(now)) return Result.Fail(PasswordResetErrors.ResetTokenExpired);
        var consumed = challenge.Consume(now);
        if (consumed.IsFailure)
        {
            return consumed;
        }

        user.ChangePassword(passwordHash, now);
        foreach (var active in await dataStore.ListActiveChallengesAsync(user.Id, cancellationToken))
        {
            if (active.Id != challenge.Id)
            {
                _ = active.Invalidate(now);
            }
        }
        dataStore.Add(new ArchiveAuditEvent("AccountPasswordReset", "ApplicationUser", user.Id, null, user.Id, now,
            outcome: challenge.Channel.ToString()));

        await dataStore.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }
}

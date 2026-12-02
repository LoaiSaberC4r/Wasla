using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Encryption;
using BuildingBlock.Application.Abstraction.Persistence;
using BuildingBlock.Application.Abstraction.Security;
using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using FluentValidation;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Persistence;
using Wasla.Application.Security;
using Wasla.Domain.Archives;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;

namespace Wasla.Application.Features.Auth;

public sealed record PatientAuthenticationMethodsQuery : IQuery<PatientAuthenticationMethodsResponse>;

public sealed record PatientAuthenticationMethodsResponse(string? Email, DateTime? EmailVerifiedOnUtc, string? ContactPhone,
    string? VerifiedMobileNumber, DateTime? MobileVerifiedOnUtc, bool LegacyVerificationRequired);

public sealed record StartPatientCredentialChangeCommand(string CurrentPassword, VerificationChannel Channel,
    string? Destination, VerificationChannel? ExistingChannel = null, bool RemoveEmail = false)
    : ICommand<PatientCredentialOperationResponse>, ITransactionalCommand<WaslaWritePersistence>;

public enum PatientCredentialOperation { VerifyExisting, StartNew, VerifyNew, Complete, Cancel }

public sealed record PatientCredentialOperationCommand(Guid OperationId, PatientCredentialOperation Action,
    string? Otp = null, string? IdempotencyKey = null)
    : ICommand<PatientCredentialOperationResponse>, ITransactionalCommand<WaslaWritePersistence>;

public sealed record PatientCredentialOperationResponse(Guid OperationId, PatientCredentialChangeStage Stage, DateTime ExpiresOnUtc,
    [property: System.Text.Json.Serialization.JsonIgnore] Error? Rejection = null);

internal sealed class StartPatientCredentialChangeValidator : AbstractValidator<StartPatientCredentialChangeCommand>
{
    public StartPatientCredentialChangeValidator()
    {
        RuleFor(x => x.CurrentPassword).NotEmpty().MaximumLength(4096);
        RuleFor(x => x.Channel).IsInEnum();
        RuleFor(x => x.ExistingChannel).IsInEnum();
        RuleFor(x => x.Destination).MaximumLength(200);
    }
}

internal sealed class PatientCredentialOperationValidator : AbstractValidator<PatientCredentialOperationCommand>
{
    public PatientCredentialOperationValidator()
    {
        RuleFor(x => x.OperationId).NotEmpty();
        RuleFor(x => x.Action).IsInEnum();
        RuleFor(x => x.Otp).MaximumLength(32);
        RuleFor(x => x.IdempotencyKey).Must(k => Guid.TryParse(k, out _)).When(x => x.Action == PatientCredentialOperation.Complete);
    }
}

internal sealed class PatientCredentialManagement(IWaslaDataStore data, IPatientIdentityStore identities,
    IPasswordService passwords, IPasswordResetProtector protector, ICurrentUser current, IDateTimeProvider clock,
    IOptionsMonitor<PatientAuthenticationOptions> options, IAuthenticationMessageDelivery delivery)
    : IQueryHandler<PatientAuthenticationMethodsQuery, PatientAuthenticationMethodsResponse>,
    ICommandHandler<StartPatientCredentialChangeCommand, PatientCredentialOperationResponse>,
    ICommandHandler<PatientCredentialOperationCommand, PatientCredentialOperationResponse>
{
    private DateTime Now => clock.UtcNow;
    private PatientAuthenticationOptions Limits => options.CurrentValue;
    private static Error InvalidOperation => PatientIdentityErrors.Conflict("PatientAuthentication.InvalidOrExpired");

    public async Task<Result<PatientAuthenticationMethodsResponse>> Handle(PatientAuthenticationMethodsQuery request, CancellationToken ct)
    {
        var user = await PatientAsync(PermissionNames.PatientProfileViewOwn, ct);
        return user is null ? Result<PatientAuthenticationMethodsResponse>.Fail(PatientIdentityErrors.Denied)
            : Result<PatientAuthenticationMethodsResponse>.Ok(new(user.Email, user.EmailVerifiedOnUtc, user.PhoneNumber,
                user.VerifiedMobileNumber, user.MobileVerifiedOnUtc, user.LegacyPatientEmailLogin));
    }

    public async Task<Result<PatientCredentialOperationResponse>> Handle(StartPatientCredentialChangeCommand request, CancellationToken ct)
    {
        await identities.LockAsync(ct);
        var user = await PatientAsync(PermissionNames.PatientProfileUpdateOwn, ct);
        if (user is null) return Reject(PatientIdentityErrors.Denied);
        if (!await passwords.VerifyAsync(request.CurrentPassword, user.PasswordHash, ct)) return Reject(AuthErrors.CurrentPasswordInvalid);

        var target = AuthenticationDestination.Normalize(request.Channel, request.Destination);
        if (request.RemoveEmail && (request.Channel != VerificationChannel.Email || request.Destination is not null ||
            user.Email is null || user.MobileVerifiedOnUtc is null || !Limits.MobileEnabled) || !request.RemoveEmail && target is null)
            return Reject(PatientIdentityErrors.Invalid);

        var trusted = request.ExistingChannel ?? (user.EmailVerifiedOnUtc is not null || user.LegacyPatientEmailLogin
            ? VerificationChannel.Email : VerificationChannel.WhatsApp);
        if ((trusted == VerificationChannel.WhatsApp || request.Channel == VerificationChannel.WhatsApp) && !Limits.MobileEnabled)
            return Reject(InvalidOperation);
        var prior = user.LegacyPatientEmailLogin && trusted == VerificationChannel.Email
            ? user.Email : AuthenticationProofBinding.ResetDestination(user, trusted);
        if (prior is null) return Reject(InvalidOperation);
        if (user.LegacyPatientEmailLogin && request.Channel == VerificationChannel.Email && target != prior)
            return Reject(PatientIdentityErrors.Conflict("PatientAuthentication.VerifyExistingEmailFirst"));
        if (!user.LegacyPatientEmailLogin && request.Channel == trusted && target == prior) return Reject(InvalidOperation);

        var now = Now;
        var operation = new PatientCredentialChange(Guid.NewGuid(), user.Id, trusted, prior, request.Channel, target,
            user.LegacyPatientEmailLogin, AuthenticationProofBinding.Account(protector, user), now, now.AddMinutes(Limits.CredentialChangeLifetimeMinutes));
        if (!await IssueAsync(operation, true, ct)) return Reject(PatientIdentityErrors.Limited);
        foreach (var stale in await identities.OpenCredentialChangesAsync(user.Id, ct)) stale.Cancel();
        data.Add(operation);
        await data.SaveChangesAsync(ct);
        return Response(operation);
    }

    public async Task<Result<PatientCredentialOperationResponse>> Handle(PatientCredentialOperationCommand request, CancellationToken ct)
    {
        await identities.LockAsync(ct);
        var user = await PatientAsync(PermissionNames.PatientProfileUpdateOwn, ct);
        if (user is null) return Reject(PatientIdentityErrors.Denied);
        var operation = await identities.CredentialChangeAsync(request.OperationId, ct);
        if (operation?.AccountId != user.Id) return Reject(InvalidOperation);
        if (request.Action == PatientCredentialOperation.Complete && operation.Stage == PatientCredentialChangeStage.Completed)
            return request.IdempotencyKey == operation.CompletionKey ? Response(operation) : Reject(InvalidOperation);
        if (!operation.IsOpen(Now) || operation.AccountBinding != AuthenticationProofBinding.Account(protector, user) ||
            operation.TargetDestination is null && !Limits.MobileEnabled ||
            !Limits.MobileEnabled && (operation.TrustedChannel == VerificationChannel.WhatsApp || operation.TargetChannel == VerificationChannel.WhatsApp))
            return Reject(InvalidOperation);

        Result<PatientCredentialOperationResponse> result;
        switch (request.Action)
        {
            case PatientCredentialOperation.VerifyExisting:
            case PatientCredentialOperation.VerifyNew:
                result = Verify(operation, request.Action == PatientCredentialOperation.VerifyExisting, request.Otp);
                break;
            case PatientCredentialOperation.StartNew:
                if (operation.Stage is not (PatientCredentialChangeStage.AwaitNewChallenge or PatientCredentialChangeStage.VerifyNew)) return Reject(InvalidOperation);
                result = await IssueAsync(operation, false, ct) ? Response(operation) : Reject(PatientIdentityErrors.Limited);
                break;
            case PatientCredentialOperation.Cancel:
                operation.Cancel();
                result = Response(operation);
                break;
            case PatientCredentialOperation.Complete:
                result = await CompleteAsync(operation, user, request.IdempotencyKey!, ct);
                break;
            default:
                return Reject(InvalidOperation);
        }
        if (result.IsSuccess) await data.SaveChangesAsync(ct);
        return result;
    }

    private async Task<ApplicationUser?> PatientAsync(string permission, CancellationToken ct)
    {
        if (!current.IsAuthenticated || current.UserId is not { } id) return null;
        var snapshot = await data.GetAccessSnapshotAsync(id, ct);
        return snapshot is { User.UserType: UserType.Patient, User.IsActive: true, User.IsFirstLogin: false, PatientId: not null } &&
            snapshot.Permissions.Contains(permission) ? await data.FindUserByIdAsync(id, ct) : null;
    }

    private async Task<bool> IssueAsync(PatientCredentialChange operation, bool existing, CancellationToken ct)
    {
        var purpose = existing ? AuthenticationDeliveryPurpose.ConfirmCredential : AuthenticationDeliveryPurpose.VerifyNewCredential;
        var channel = existing ? operation.TrustedChannel : operation.TargetChannel;
        var destination = existing ? operation.TrustedDestination : operation.TargetDestination!;
        var now = Now;
        if (!await delivery.CanIssueAsync(purpose, channel, destination, operation.AccountId, now, ct)) return false;
        var ttl = Limits.OtpLifetimeMinutes;
        var expires = now.AddMinutes(ttl);
        if (expires > operation.ExpiresOnUtc) expires = operation.ExpiresOnUtc;
        if (expires <= Now) return false;
        var id = Guid.NewGuid();
        var otp = protector.GenerateOtp(Limits.OtpLength);
        operation.Issue(id, protector.HashOtp(OtpScope(operation, id, existing, otp)), expires, now, existing);
        await delivery.QueueAsync(purpose, id, channel, destination, operation.AccountId, otp, expires,
            new PatientEmailVerificationEmail(otp, ttl), ct);
        return true;
    }

    private Result<PatientCredentialOperationResponse> Verify(PatientCredentialChange operation, bool existing, string? otp)
    {
        if (operation.ChallengeId is not { } id || !operation.CanVerify(id, existing, Now, Limits.MaximumAttempts)) return Reject(InvalidOperation);
        if (otp is not { Length: >= 6 and <= 9 } || !otp.All(char.IsAsciiDigit) || !protector.VerifyOtp(OtpScope(operation, id, existing, otp), operation.OtpHash!))
        {
            operation.RejectOtp();
            return Response(operation, operation.Attempts >= Limits.MaximumAttempts ? PatientIdentityErrors.Limited : PatientIdentityErrors.Otp);
        }
        operation.Confirm(existing);
        return Response(operation);
    }

    private async Task<Result<PatientCredentialOperationResponse>> CompleteAsync(PatientCredentialChange operation, ApplicationUser user,
        string key, CancellationToken ct)
    {
        if (operation.Stage != PatientCredentialChangeStage.Ready) return Reject(InvalidOperation);
        var oldEmail = user.EmailVerifiedOnUtc is not null || operation.EnrollLegacyEmail ? user.Email : null;
        var oldMobile = user.VerifiedMobileNumber;
        if (operation.TargetDestination is { } destination)
        {
            var existing = operation.TargetChannel == VerificationChannel.Email ? await data.FindUserByEmailAsync(destination, ct)
                : await data.FindPatientUserByVerifiedMobileAsync(destination, ct);
            if (existing is not null && existing.Id != user.Id) return Reject(PatientIdentityErrors.Conflict("Identity.AlreadyRegistered"));
        }
        var now = Now;
        if (!operation.IsOpen(now)) return Reject(InvalidOperation);
        if (operation.EnrollLegacyEmail)
        {
            var trusted = user.EstablishPatientCredential(VerificationChannel.Email, operation.TrustedDestination, now);
            if (trusted.IsFailure) return Result<PatientCredentialOperationResponse>.Fail(trusted.Errors);
        }
        var change = operation.TargetDestination is null ? user.RemovePatientEmail() :
            user.EstablishPatientCredential(operation.TargetChannel, operation.TargetDestination, now);
        if (change.IsFailure) return Result<PatientCredentialOperationResponse>.Fail(change.Errors);

        operation.Complete(key);
        foreach (var other in await identities.OpenCredentialChangesAsync(user.Id, ct))
            if (other.Id != operation.Id) other.Cancel();
        foreach (var challenge in await data.ListActiveChallengesAsync(user.Id, ct)) _ = challenge.Invalidate(now);
        data.Add(new ArchiveAuditEvent("PatientAuthenticationMethodsChanged", "ApplicationUser", user.Id, null, user.Id, now,
            outcome: operation.TargetDestination is null ? "EmailRemoved" : operation.TargetChannel.ToString()));
        if (oldEmail is not null)
            await delivery.QueueAsync(AuthenticationDeliveryPurpose.SecurityNotice, operation.Id, VerificationChannel.Email, oldEmail, user.Id, "", now.AddHours(1), null, ct);
        if (oldMobile is not null && Limits.MobileEnabled && Limits.WhatsAppDeliveryEnabled)
            await delivery.QueueAsync(AuthenticationDeliveryPurpose.SecurityNotice, operation.Id, VerificationChannel.WhatsApp, oldMobile, user.Id, "", now.AddHours(1), null, ct);
        return Response(operation);
    }

    private static string OtpScope(PatientCredentialChange change, Guid id, bool existing, string otp) => FormattableString.Invariant(
        $"patient-credential-change:otp:v1:{change.Id:N}:{id:N}:{change.AccountId:N}:{existing}:{change.AccountBinding}:{change.TrustedChannel}:{change.TrustedDestination}:{change.TargetChannel}:{change.TargetDestination}:{change.ExpiresOnUtc.Ticks}:{otp}");

    private static Result<PatientCredentialOperationResponse> Reject(Error error) => Result<PatientCredentialOperationResponse>.Fail(error);
    private static Result<PatientCredentialOperationResponse> Response(PatientCredentialChange operation, Error? error = null) =>
        Result<PatientCredentialOperationResponse>.Ok(new(operation.Id, operation.Stage, operation.ExpiresOnUtc, error));
}

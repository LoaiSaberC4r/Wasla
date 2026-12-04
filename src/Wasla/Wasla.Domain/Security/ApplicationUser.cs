using BuildingBlock.Domain.EntitiesHelper;
using BuildingBlock.Domain.Primitive;
using BuildingBlock.Domain.Results;
using Wasla.Domain.Common;
using Wasla.Domain.Resources;

namespace Wasla.Domain.Security;

public sealed class ApplicationUser : AggregateRoot<Guid>, IAuditableEntity
{
    private readonly List<UserRole> _userRoles = [];

    private ApplicationUser()
    {
    }

    private ApplicationUser(
        Guid id,
        string userName,
        string? email,
        string? phoneNumber,
        string passwordHash,
        UserType userType,
        bool isFirstLogin,
        DateTime passwordChangedOnUtc,
        Guid? createdByApplicationUserId)
        : base(id)
    {
        UserName = userName;
        Email = email;
        PhoneNumber = phoneNumber;
        PasswordHash = passwordHash;
        UserType = userType;
        IsActive = true;
        IsFirstLogin = isFirstLogin;
        PasswordChangedOnUtc = passwordChangedOnUtc;
        CreatedByApplicationUserId = createdByApplicationUserId;
    }

    public string UserName { get; private set; } = string.Empty;
    public string? Email { get; private set; }
    public DateTime? EmailVerifiedOnUtc { get; private set; }
    public string? VerifiedMobileNumber { get; private set; }
    public DateTime? MobileVerifiedOnUtc { get; private set; }
    public bool LegacyPatientEmailLogin { get; private set; }
    public string? PhoneNumber { get; private set; }
    public Guid? PhoneRevision { get; private set; }
    public string PasswordHash { get; private set; } = string.Empty;
    public UserType UserType { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsFirstLogin { get; private set; }
    public DateTime PasswordChangedOnUtc { get; private set; }
    public Guid? CreatedByApplicationUserId { get; private set; }
    public DateTime CreatedOnUtc { get; set; }
    public DateTime? ModifiedOnUtc { get; set; }
    public IReadOnlyCollection<UserRole> UserRoles => _userRoles.AsReadOnly();
    public bool CanLogInByEmail => Email is not null &&
        (UserType != UserType.Patient || EmailVerifiedOnUtc is not null || LegacyPatientEmailLogin);

    public static Result<ApplicationUser> Create(
        Guid id,
        string userName,
        string? email,
        string? phoneNumber,
        string passwordHash,
        UserType userType,
        bool isFirstLogin,
        DateTime passwordChangedOnUtc,
        Guid? createdByApplicationUserId = null)
    {
        var normalizedUserName = userName?.Trim() ?? string.Empty;
        var normalizedEmail = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
        if (!PhoneNumberPolicy.TryOptional(phoneNumber, out var normalizedPhone, allowLandline: !UsesMobile(userType)))
            return Result<ApplicationUser>.Fail(InvalidPhone());
        if (id == Guid.Empty ||
            normalizedUserName.Length is 0 or > 100 ||
            (normalizedEmail is null && (userType != UserType.Patient || !isFirstLogin)) ||
            normalizedEmail?.Length > 200 ||
            normalizedPhone?.Length > 30 ||
            string.IsNullOrWhiteSpace(passwordHash) ||
            passwordHash.Length > 1000 ||
            !Enum.IsDefined(userType))
        {
            return Result<ApplicationUser>.Fail(Error.Domain(
                "Identity.InvalidApplicationUser",
                ErrorMessage.ApplicationUserNotFound));
        }

        var user = new ApplicationUser(
            id,
            normalizedUserName,
            normalizedEmail,
            normalizedPhone,
            passwordHash,
            userType,
            isFirstLogin,
            RequireUtc(passwordChangedOnUtc),
            createdByApplicationUserId);
        if (userType == UserType.Patient)
        {
            user.IsActive = !isFirstLogin;
        }
        return Result<ApplicationUser>.Ok(user);
    }

    public static Result<ApplicationUser> CreateVerifiedPatient(Guid id, string userName, string destination,
        VerificationChannel channel, string phoneNumber, string passwordHash, DateTime now)
    {
        var mobile = PhoneNumberPolicy.Normalize(phoneNumber);
        if (mobile is null || channel == VerificationChannel.WhatsApp &&
            mobile.National != PhoneNumberPolicy.Normalize(destination)?.National)
            return Result<ApplicationUser>.Fail(InvalidPhone());
        var result = Create(id, userName, channel == VerificationChannel.Email ? destination : null,
            mobile.National, passwordHash, UserType.Patient, true, now);
        if (result.IsFailure) return result;
        var activation = result.Value.CompletePatientActivation(channel, destination, passwordHash, now);
        return activation.IsSuccess ? result : Result<ApplicationUser>.Fail(activation.Errors);
    }

    public Result CompletePatientActivation(VerificationChannel channel, string destination, string passwordHash, DateTime now)
    {
        if (UserType != UserType.Patient || IsActive || !IsFirstLogin ||
            channel == VerificationChannel.Email && Email != Patients.PatientIdentityEmail.Normalize(destination) ||
            channel == VerificationChannel.WhatsApp && (Email is not null ||
                PhoneNumberPolicy.Normalize(PhoneNumber)?.National != PhoneNumberPolicy.Normalize(destination)?.National))
            return Result.Fail(InvalidCredential());
        var established = EstablishPatientCredential(channel, destination, now);
        if (established.IsFailure) return established;
        ChangePassword(passwordHash, now);
        Activate();
        return Result.Ok();
    }

    public Result EstablishPatientCredential(VerificationChannel channel, string destination, DateTime verifiedOnUtc)
    {
        if (UserType != UserType.Patient) return Result.Fail(InvalidCredential());
        switch (channel)
        {
            case VerificationChannel.Email when Patients.PatientIdentityEmail.Normalize(destination) is { } email &&
                Patients.PatientIdentityEmail.IsValid(email):
                if (LegacyPatientEmailLogin && Email != email) return Result.Fail(InvalidCredential());
                Email = email;
                EmailVerifiedOnUtc = RequireUtc(verifiedOnUtc);
                break;
            case VerificationChannel.WhatsApp when PhoneNumberPolicy.Normalize(destination) is { } mobile:
                // Legacy patients must establish ownership of their existing email before ordinary mobile enrollment.
                if (LegacyPatientEmailLogin) return Result.Fail(InvalidCredential());
                SetVerifiedMobile(mobile, verifiedOnUtc);
                break;
            default:
                return Result.Fail(InvalidCredential());
        }

        LegacyPatientEmailLogin = false;
        return Result.Ok();
    }

    public Result RemovePatientEmail()
    {
        if (UserType != UserType.Patient || MobileVerifiedOnUtc is null || VerifiedMobileNumber is null)
            return Result.Fail(InvalidCredential());
        Email = null;
        EmailVerifiedOnUtc = null;
        LegacyPatientEmailLogin = false;
        return Result.Ok();
    }

    public Result ApplyPatientAccountRecovery(string mobile, string passwordHash, DateTime now)
    {
        if (UserType != UserType.Patient || !IsActive || IsFirstLogin || PhoneNumberPolicy.Normalize(mobile) is not { } verified)
            return Result.Fail(InvalidCredential());
        ChangePassword(passwordHash, now);
        SetVerifiedMobile(verified, now);
        return RemovePatientEmail();
    }

    private void SetVerifiedMobile(NormalizedPhone mobile, DateTime verifiedOnUtc)
    {
        VerifiedMobileNumber = mobile.National;
        MobileVerifiedOnUtc = RequireUtc(verifiedOnUtc);
        // WhatsApp deliveries snapshot the revision of both the contact and verified mobile bindings.
        PhoneRevision = Guid.NewGuid();
    }

    public void ChangePassword(string passwordHash, DateTime changedOnUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        if (passwordHash.Length > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(passwordHash));
        }

        PasswordHash = passwordHash;
        PasswordChangedOnUtc = RequireUtc(changedOnUtc);
        IsFirstLogin = false;
    }

    public Result UpdateContact(string? email, string? phoneNumber)
    {
        if (UserType == UserType.Patient) return UpdateContactPhone(phoneNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        var normalizedEmail = email.Trim().ToLowerInvariant();
        if (normalizedEmail.Length > 200) throw new ArgumentOutOfRangeException(nameof(email));
        var result = UpdateContactPhone(phoneNumber);
        if (result.IsSuccess) Email = normalizedEmail;
        return result;
    }

    public Result UpdateContactPhone(string? phoneNumber)
    {
        if (!PhoneNumberPolicy.TryOptional(phoneNumber, out var normalizedPhone, allowLandline: !UsesMobile(UserType), existing: PhoneNumber))
            return Result.Fail(InvalidPhone());

        if (!PhoneNumberPolicy.Equivalent(PhoneNumber, normalizedPhone)) PhoneRevision = Guid.NewGuid();
        PhoneNumber = normalizedPhone;
        return Result.Ok();
    }

    public void Activate() => IsActive = true;

    public void Deactivate() => IsActive = false;

    private static bool UsesMobile(UserType type) => type is UserType.Patient or UserType.Doctor or UserType.Reception;
    private static Error InvalidPhone() => Error.Validation("Identity.InvalidMobileNumber", "Enter a valid Egyptian mobile number.");
    private static Error InvalidCredential() => Error.Conflict("Identity.InvalidCredentialState", "The account cannot use this authentication method.");

    private static DateTime RequireUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
}


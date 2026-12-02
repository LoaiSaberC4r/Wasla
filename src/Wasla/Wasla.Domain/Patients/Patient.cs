using BuildingBlock.Domain.EntitiesHelper;
using BuildingBlock.Domain.Primitive;
using BuildingBlock.Domain.Results;
using Wasla.Domain.Common;

namespace Wasla.Domain.Patients;

public sealed class Patient : AggregateRoot<Guid>, IAuditableEntity
{
    private Patient()
    {
    }

    private Patient(
        Guid id,
        string nameAr,
        string? nameEn,
        DateOnly dateOfBirth,
        Gender gender,
        string? phoneNumber,
        string? email,
        string? profileImageMediaKey,
        string? personalIdFrontMediaKey,
        string? personalIdBackMediaKey)
        : base(id)
    {
        NameAr = nameAr;
        NameEn = nameEn;
        DateOfBirth = dateOfBirth;
        Gender = gender;
        PhoneNumber = phoneNumber;
        Email = email;
        ProfileImageMediaKey = profileImageMediaKey;
        PersonalIdFrontMediaKey = personalIdFrontMediaKey;
        PersonalIdBackMediaKey = personalIdBackMediaKey;
    }

    // Registration provenance is audit metadata, never Patient ownership or clinical scope.
    public Guid? RegistrationDoctorPracticeId { get; private set; }
    public Guid? RegistrationReceptionApplicationUserId { get; private set; }
    public DateTime? ReceptionRegisteredOnUtc { get; private set; }
    public void StampReceptionRegistration(Guid practice, Guid actor, DateTime now)
    {
        if (practice == Guid.Empty || actor == Guid.Empty || RegistrationDoctorPracticeId is not null) throw new InvalidOperationException("Registration provenance already stamped or invalid.");
        RegistrationDoctorPracticeId = practice; RegistrationReceptionApplicationUserId = actor; ReceptionRegisteredOnUtc = now;
    }
    public string NameAr { get; private set; } = string.Empty;
    public string? NameEn { get; private set; }
    public DateOnly DateOfBirth { get; private set; }
    public Gender Gender { get; private set; }
    public string? PhoneNumber { get; private set; }
    public string? Email { get; private set; }
    public string? ProfileImageMediaKey { get; private set; }
    public string? PersonalIdFrontMediaKey { get; private set; }
    public string? PersonalIdBackMediaKey { get; private set; }
    public DateTime CreatedOnUtc { get; set; }
    public DateTime? ModifiedOnUtc { get; set; }
    public byte[] RowVersion { get; private set; } = [];

    public static Result<Patient> Create(
        Guid id,
        string nameAr,
        string? nameEn,
        DateOnly dateOfBirth,
        Gender gender,
        string? phoneNumber,
        string? email,
        string? profileImageMediaKey,
        string? personalIdFrontMediaKey,
        string? personalIdBackMediaKey,
        DateOnly today)
    {
        var normalizedAr = NormalizeRequired(nameAr);
        var normalizedEn = Normalize(nameEn);
        if (!PhoneNumberPolicy.TryOptional(phoneNumber, out var normalizedPhone, allowLandline: true))
            return Result<Patient>.Fail(PatientErrors.Invalid);
        var normalizedEmail = Normalize(email)?.ToLowerInvariant();
        if (id == Guid.Empty ||
            normalizedAr.Length is 0 or > 200 || normalizedEn?.Length > 200 ||
            normalizedPhone?.Length > 30 || !PatientIdentityEmail.IsValid(normalizedEmail) ||
            dateOfBirth == default || dateOfBirth > today ||
            gender is not Gender.Male and not Gender.Female)
        {
            return Result<Patient>.Fail(PatientErrors.Invalid);
        }

        return Result<Patient>.Ok(new Patient(
            id, normalizedAr, normalizedEn, dateOfBirth, gender, normalizedPhone, normalizedEmail,
            Normalize(profileImageMediaKey), Normalize(personalIdFrontMediaKey), Normalize(personalIdBackMediaKey)));
    }

    public Result UpdateProfile(
        string nameAr,
        string? nameEn,
        string? phoneNumber,
        string? email,
        string? profileImageMediaKey = null,
        bool replaceProfileImage = false)
    {
        var normalizedAr = NormalizeRequired(nameAr);
        var normalizedEn = Normalize(nameEn);
        if (!PhoneNumberPolicy.TryOptional(phoneNumber, out var normalizedPhone, allowLandline: true, existing: PhoneNumber))
            return Result.Fail(PatientErrors.Invalid);
        var normalizedEmail = Normalize(email)?.ToLowerInvariant();
        if (normalizedAr.Length is 0 or > 200 || normalizedEn?.Length > 200 ||
            normalizedPhone?.Length > 30 || !PatientIdentityEmail.IsValid(normalizedEmail))
        {
            return Result.Fail(PatientErrors.Invalid);
        }

        NameAr = normalizedAr;
        NameEn = normalizedEn;
        PhoneNumber = normalizedPhone;
        Email = normalizedEmail;
        if (replaceProfileImage)
        {
            ProfileImageMediaKey = Normalize(profileImageMediaKey);
        }

        return Result.Ok();
    }

    public int GetAge(DateOnly today)
    {
        var age = today.Year - DateOfBirth.Year;
        if (DateOfBirth > today.AddYears(-age))
        {
            age--;
        }

        return age;
    }
    // Called only by the reviewed identity-correction workflow. Identity/account
    // email, PatientId, clinical ownership and contacts are preserved.
    public Result CorrectIdentity(string nameAr, string? nameEn, DateOnly birth, Gender gender, DateOnly today)
    {
        var ar = NormalizeRequired(nameAr); var en = Normalize(nameEn);
        if (ar.Length is 0 or > 200 || en?.Length > 200 || birth == default || birth > today || gender is not (Gender.Male or Gender.Female))
            return Result.Fail(PatientErrors.Invalid);
        NameAr = ar; NameEn = en; DateOfBirth = birth; Gender = gender; return Result.Ok();
    }

    private static string NormalizeRequired(string? value) => value?.Trim() ?? string.Empty;

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

using BuildingBlock.Application.Exceptions;
using BuildingBlock.Domain.Results;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;
namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
internal sealed class PatientIdentityPersistenceErrorMapper : IExceptionToErrorMapper
{
    public bool TryMap(Exception exception, out Error error)
    {
        error = null!;
        if (exception is SqlException { Number: 51005 }) { error = PatientIdentityErrors.Conflict("PatientClaims.ConcurrencyConflict"); return true; }
        if (exception is DbUpdateConcurrencyException profile && profile.Entries.Any(e => e.Entity is Patient))
        { error = PatientErrors.ConcurrencyConflict; return true; }
        if (exception is DbUpdateConcurrencyException reset && reset.Entries.Any(e => e.Entity is PasswordResetChallenge))
        { error = PatientIdentityErrors.Conflict("Auth.PasswordReset.ConcurrencyConflict"); return true; }
        if (exception is DbUpdateConcurrencyException user && user.Entries.Any(e => e.Entity is ApplicationUser))
        { error = PatientIdentityErrors.Conflict("Identity.ConcurrencyConflict"); return true; }
        if (exception is DbUpdateConcurrencyException c && c.Entries.Any(e => e.Entity is PatientClaimRequest or PatientOnboardingChallenge or PatientActivationInvitation or PatientIdentityAttestation or PatientDuplicateCase or PatientCredentialChange or AccountRecoveryRequest))
        { error = PatientIdentityErrors.Conflict("PatientClaims.ConcurrencyConflict"); return true; }
        if (exception is DbUpdateException { InnerException: SqlException sql } && sql.Number is 2601 or 2627)
        {
            if (sql.Message.Contains("UX_Patients_NormalizedEmail", StringComparison.Ordinal)) error = PatientIdentityErrors.Conflict("Patient.AlreadyExists");
            else if (sql.Message.Contains("UX_ApplicationUsers_Email", StringComparison.Ordinal)) error = PatientIdentityErrors.Conflict("Identity.AlreadyRegistered");
            else if (sql.Message.Contains("UX_ApplicationUsers_VerifiedMobileNumber", StringComparison.Ordinal)) error = PatientIdentityErrors.Conflict("Identity.MobileAlreadyRegistered");
            else if (sql.Message.Contains("UX_AccountRecoveryRequests_ApprovedAccount", StringComparison.Ordinal)) error = PatientIdentityErrors.Conflict("AccountRecovery.ConcurrencyConflict");
            else if (sql.Message.Contains("UX_PasswordResetChallenges_Current_ApplicationUserId", StringComparison.Ordinal)) error = PatientIdentityErrors.Conflict("Auth.PasswordReset.ConcurrencyConflict");
            else if (sql.Message.Contains("UX_ApplicationUsers_UserName", StringComparison.Ordinal)) error = PatientIdentityErrors.Conflict("Identity.UserNameAlreadyExists");
            else if (exception is DbUpdateException update && update.Entries.Any(e => e.Entity is PatientClaimRequest or PatientActivationInvitation or PatientIdentityAttestation or PatientDuplicateCase or PatientAccountLink)) error = PatientIdentityErrors.Conflict("PatientClaims.ConcurrencyConflict");
        }
        return error is not null;
    }
}

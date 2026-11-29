using BuildingBlock.Application.Exceptions;
using BuildingBlock.Domain.Results;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Subscriptions;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class SubscriptionPersistenceErrorMapper : IExceptionToErrorMapper
{
    public bool TryMap(Exception exception, out Error error)
    {
        error = null!;
        if (exception is DbUpdateConcurrencyException concurrency && concurrency.Entries.Any(e => e.Entity.GetType().Namespace == typeof(DoctorSubscription).Namespace))
        { error = SubscriptionErrors.Conflict(); return true; }
        var inner = exception;
        while (inner.InnerException is not null && inner is not SqlException) inner = inner.InnerException;
        if (inner is SqlException sql && (sql.Number is 51060 or 51063 or 51064 or 51065 || sql.Number is 2601 or 2627 && exception is DbUpdateException update && update.Entries.Any(e => e.Entity.GetType().Namespace == typeof(DoctorSubscription).Namespace)))
        {
            var code = sql.Number == 51064 ? "AddOnPeriodOverlap" : sql.Number == 51065 ? "AddOnScopeChanged" :
                sql.Number == 51063 ? "PeriodOverlap" : sql.Message.Contains("UX_OneTrialPerDoctor", StringComparison.Ordinal) ? "TrialAlreadyUsed" :
                sql.Message.Contains("PK_PracticeAddOnCredits", StringComparison.Ordinal) ? "AddOnCreditConsumed" :
                sql.Message.Contains("IX_SubscriptionMutationReceipts_IdempotencyKey", StringComparison.Ordinal) ? "IdempotencyConflict" :
                sql.Message.Contains("IX_SubscriptionPayments_IdempotencyKey", StringComparison.Ordinal) ? "PaymentAlreadyRecorded" : "ConcurrencyConflict";
            error = SubscriptionErrors.Conflict(code); return true;
        }
        return false;
    }
}

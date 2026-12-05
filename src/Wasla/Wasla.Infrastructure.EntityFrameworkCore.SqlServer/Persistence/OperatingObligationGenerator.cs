using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Features.OperatingFinance;
using Wasla.Application.Features.Reporting;
using Wasla.Application.Features.Subscriptions;
using Wasla.Application.Features.Tickets.Common;
using Wasla.Application.Persistence;
using Wasla.Domain.Common;
using Wasla.Domain.OperatingFinance;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class OperatingObligationGenerator(WaslaDbContext db, ITicketQueueLock coordination,
    IDateTimeProvider clock, IOptions<Phase18Options> options, ISubscriptionDataStore subscriptions) : IOperatingObligationGenerator
{
    public async Task<int> GenerateAsync(Guid? doctorId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(options.Value.DefaultReportTimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, timeZone));
        var total = 0;
        Guid? after = null;
        while (true)
        {
            var candidates = await db.OperatingFinancialPlans.AsNoTracking().Where(p => (doctorId == null || p.DoctorId == doctorId) &&
                p.EffectiveFrom <= today && (after == null || p.Id.CompareTo(after.Value) > 0))
                .OrderBy(p => p.Id).Select(p => new { p.Id, p.DoctorId }).Take(100).ToArrayAsync(ct);
            if (candidates.Length == 0) break;
            foreach (var candidate in candidates)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var id = candidate.Id;
                var doctor = candidate.DoctorId;
                await subscriptions.AcquireSubscriptionCapacityLockAsync(doctor, ct);
                await coordination.AcquireIdempotencyAsync(Guid.Empty, "OperatingFinanceDoctor", doctor.ToString("N"), ct);
                var effectiveNow = clock.UtcNow;
                var plan = await db.OperatingFinancialPlans.AsNoTracking().Include(p => p.Revisions).ThenInclude(r => r.Allocations)
                    .AsSplitQuery().SingleOrDefaultAsync(p => p.Id == id && p.DoctorId == doctor &&
                        db.Doctors.Any(d => d.Id == doctor && d.ApprovalStatus == DoctorApprovalStatus.Approved &&
                            db.ApplicationUsers.Any(u => u.Id == d.ApplicationUserId && u.IsActive)), ct);
                if (plan is null) continue;
                var generated = (await db.OperatingObligations.AsNoTracking().Where(o => o.PlanId == id)
                    .Select(o => o.OccurrenceKey!).ToArrayAsync(ct)).ToHashSet(StringComparer.Ordinal);
                var assigned = plan.Kind == OperatingPlanKind.Salary
                    ? await (from reception in db.Receptions.AsNoTracking()
                        join assignedPractice in db.ReceptionPracticeAssignments.AsNoTracking().Where(a => a.IsActive)
                            on reception.Id equals assignedPractice.ReceptionId into receptionPractices
                        from assignment in receptionPractices.DefaultIfEmpty()
                        where reception.Id == plan.ReceptionId && reception.OwnerDoctorId == doctor &&
                            db.ApplicationUsers.Any(u => u.Id == reception.ApplicationUserId && u.IsActive)
                        select (Guid?)assignment.DoctorPracticeId).ToArrayAsync(ct)
                    : [];
                if (plan.Kind == OperatingPlanKind.Salary && assigned.Length == 0) continue;
                IReadOnlyList<SubscriptionReadWindow>? windows = null;
                var assignedIds = assigned.ToHashSet();
                var revisions = plan.Revisions.OrderByDescending(r => r.EffectiveFrom).ThenByDescending(r => r.RevisionNumber)
                    .ToLookup(r => r.IsLifecycleChange);
                var endedFrom = revisions[true].Where(r => r.Status == OperatingPlanStatus.Ended)
                    .Select(r => (DateOnly?)r.EffectiveFrom).Min();
                var currentMonth = new DateOnly(today.Year, today.Month, 1);
                var added = 0;
                for (var month = plan.FirstCoveredMonth; month <= currentMonth; month = month.AddMonths(1))
                {
                    if (added >= 24) break;
                    var key = month.ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture);
                    if (generated.Contains(key)) continue;
                    var terms = revisions[false].FirstOrDefault(r => r.EffectiveFrom <=
                        (plan.Kind == OperatingPlanKind.Salary ? month : OperatingFinancialPolicy.DueDate(month.Year, month.Month, r.DueDay)));
                    if (terms is null) continue;
                    var due = OperatingFinancialPolicy.DueDate(month.Year, month.Month, terms.DueDay);
                    // Create the eligible current calendar occurrence before its due day, so Upcoming
                    // liabilities and the projected result are visible. No future calendar cycle is generated.
                    if (due < terms.EffectiveFrom || terms.EffectiveTo < due) continue;
                    var lifecycle = revisions[true].FirstOrDefault(r => r.EffectiveFrom <= due);
                    if (lifecycle is not null && lifecycle.Status != OperatingPlanStatus.Active) continue;
                    if (plan.Kind == OperatingPlanKind.Salary)
                    {
                        var endOfMonth = month.AddMonths(1).AddDays(-1);
                        if (terms.EffectiveTo < endOfMonth ||
                            endedFrom < endOfMonth ||
                            terms.Allocations.Any(a => !assignedIds.Contains(a.PracticeId))) continue;
                    }
                    else
                    {
                        var anchor = new DateOnly(terms.EffectiveFrom.Year, terms.EffectiveFrom.Month, 1);
                        var monthDifference = (month.Year - anchor.Year) * 12 + month.Month - anchor.Month;
                        if (monthDifference < 0 || monthDifference % (int)terms.Cadence != 0) continue;
                    }
                    var occurrence = plan.Kind == OperatingPlanKind.Salary || terms.EffectiveFrom < month ? month : terms.EffectiveFrom;
                    var occurrenceUtc = ReportingTimeScope.DateBoundaryUtc(occurrence, timeZone);
                    if (occurrenceUtc > effectiveNow) continue;
                    var created = OperatingObligation.Create(Guid.NewGuid(), doctor,
                        plan.Kind == OperatingPlanKind.Salary ? OperatingObligationKind.Salary : OperatingObligationKind.RecurringExpense,
                        id, plan.ReceptionId, key, month, due, terms.Amount, terms.AmountPolicy, terms.Category,
                        terms.DescriptionAr, terms.DescriptionEn, terms.Allocations.Select(a => new PracticeAllocationPercentage(a.PracticeId, a.Percentage)).ToArray(),
                        plan.CreatedByApplicationUserId, effectiveNow);
                    if (created.IsFailure) throw new InvalidOperationException("OperatingFinance.InvalidStoredPlan");
                    // Read once for generating occurrences in this transaction. The next plan
                    // reacquires both locks and observes the then-current commercial windows.
                    windows ??= await subscriptions.ReadWindowsAsync(doctor, effectiveNow, ct);
                    var proof = OperatingCommercialCoverage.Prove(created.Value.Revisions.Single().Id, terms.Allocations.Select(a => a.PracticeId),
                        windows, plan.Kind == OperatingPlanKind.Salary, occurrenceUtc, currentOnly: false);
                    if (proof is null) continue;
                    db.OperatingObligations.Add(created.Value);
                    db.Set<OperatingCommitmentCoverage>().AddRange(proof);
                    db.OperatingFinanceHistories.Add(new(Guid.NewGuid(), doctor, "Obligation", created.Value.Id,
                        "Generated", "ScheduledGeneration", null, effectiveNow, created.Value.Revisions.Single().Id));
                    ++added;
                }
                if (added > 0) await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                total += added;
                db.ChangeTracker.Clear();
            }
            after = candidates[^1].Id;
        }
        return total;
    }
}

internal sealed class OperatingObligationBackgroundService(IServiceScopeFactory factory,
    IOptions<Phase18Options> options, ILogger<OperatingObligationBackgroundService> logger) : BackgroundService
{
    private static readonly Action<ILogger, Guid, string, Exception?> LogGenerationFailure = LoggerMessage.Define<Guid, string>(
        LogLevel.Error, new EventId(18001, "GenerationFailure"), "Operating obligation generation failed. RunId {RunId}, ErrorType {ErrorType}");
    private static readonly Action<ILogger, Guid, Exception?> LogEvidenceFailure = LoggerMessage.Define<Guid>(
        LogLevel.Error, new EventId(18002, "GenerationEvidenceFailure"), "Generation failure evidence could not be persisted. RunId {RunId}");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ObligationGenerationEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.ObligationGenerationIntervalSeconds));
        do
        {
            var runId = Guid.NewGuid();
            var started = DateTime.UtcNow;
            try
            {
                await using var scope = factory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
                db.Set<OperatingGenerationRun>().Add(new(runId, started)); await db.SaveChangesAsync(stoppingToken);
                var count = await scope.ServiceProvider.GetRequiredService<IOperatingObligationGenerator>().GenerateAsync(null, stoppingToken);
                var run = await db.Set<OperatingGenerationRun>().SingleAsync(r => r.Id == runId, stoppingToken);
                run.Finish(DateTime.UtcNow, count); await db.SaveChangesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Persist only a safe classification; exception text may contain database details.
                LogGenerationFailure(logger, runId, ex.GetType().Name, null);
                try
                {
                    await using var scope = factory.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
                    var run = await db.Set<OperatingGenerationRun>().SingleOrDefaultAsync(r => r.Id == runId, stoppingToken);
                    if (run is null) { run = new(runId, started); db.Set<OperatingGenerationRun>().Add(run); }
                    run.Finish(DateTime.UtcNow, 0, "OperatingFinance.GenerationFailed"); await db.SaveChangesAsync(stoppingToken);
                }
                catch (Exception recordFailure) when (recordFailure is not OperationCanceledException)
                { LogEvidenceFailure(logger, runId, null); }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

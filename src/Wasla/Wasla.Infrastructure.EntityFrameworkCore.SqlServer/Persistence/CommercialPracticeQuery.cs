using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Subscriptions;
using Wasla.Domain.Common;
using Wasla.Domain.Practices;
using Wasla.Domain.Subscriptions;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal static class CommercialPracticeQuery
{
    internal sealed class CurrentPracticeCoverage
    {
        public Guid PracticeId { get; init; }
        public Guid AllocationId { get; init; }
        public Guid SubscriptionId { get; init; }
    }

    internal static IQueryable<CurrentPracticeCoverage> CurrentPracticeCoverages(this WaslaDbContext db, DateTime now) =>
        from a in db.PracticeSubscriptionAllocations.AsNoTracking()
        join p in db.DoctorPractices.AsNoTracking() on a.DoctorPracticeId equals p.Id
        join s in db.DoctorSubscriptions.AsNoTracking() on a.SubscriptionContractId equals s.SubscriptionContractId
        join d in db.Doctors.AsNoTracking() on s.DoctorId equals d.Id
        join u in db.ApplicationUsers.AsNoTracking() on d.ApplicationUserId equals u.Id
        where s.DoctorId == p.DoctorId && d.ApprovalStatus == DoctorApprovalStatus.Approved && u.IsActive &&
              a.ReleasedAtUtc == null && a.AllocatedFromUtc <= now &&
              (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Scheduled) && s.StartsAtUtc <= now && now < s.EndsAtUtc &&
              (!db.SubscriptionAllocationSelections.Any(x => x.SubscriptionId == s.Id && x.AppliedOnUtc == null) ||
                  db.SubscriptionRetainedPractices.Any(r => r.SubscriptionId == s.Id && r.AllocationId == a.Id) &&
                  !db.SubscriptionRetainedPractices.Any(r => r.SubscriptionId == s.Id && !db.PracticeSubscriptionAllocations.Any(current =>
                      current.Id == r.AllocationId && current.ReleasedAtUtc == null && current.SubscriptionContractId == s.SubscriptionContractId)))
        select new CurrentPracticeCoverage { PracticeId = p.Id, AllocationId = a.Id, SubscriptionId = s.Id };

    internal static IQueryable<DoctorPractice> PubliclyCoveredPractices(this WaslaDbContext db, DateTime now)
    {
        var effective = db.CurrentPracticeCoverages(now);
        return db.DoctorPractices.AsNoTracking().Where(p => effective.Any(c => c.PracticeId == p.Id &&
            db.SubscriptionFeatureSnapshots.Any(f => f.SubscriptionId == c.SubscriptionId && f.EffectiveUntilUtc == null &&
                (f.EffectiveFromUtc == null || f.EffectiveFromUtc <= now) && f.FeatureCodeSnapshot == "PUBLIC_DISCOVERY" && f.AccessLevel == FeatureAccessLevel.Full) &&
            db.SubscriptionFeatureSnapshots.Any(f => f.SubscriptionId == c.SubscriptionId && f.EffectiveUntilUtc == null &&
                (f.EffectiveFromUtc == null || f.EffectiveFromUtc <= now) && f.FeatureCodeSnapshot == "ONLINE_BOOKING" && f.AccessLevel == FeatureAccessLevel.Full)));
    }

    internal static IQueryable<Guid> PracticesWithAdvancedScheduling(this WaslaDbContext db, DateTime now) =>
        db.CurrentPracticeCoverages(now).Where(c =>
            db.SubscriptionFeatureSnapshots.Any(f => f.SubscriptionId == c.SubscriptionId && f.FeatureCodeSnapshot == PracticeAddOnCatalog.Scheduling &&
                f.AccessLevel == FeatureAccessLevel.Full && (f.EffectiveFromUtc == null || f.EffectiveFromUtc <= now) &&
                (f.EffectiveUntilUtc == null || now < f.EffectiveUntilUtc)) ||
            db.PracticeAddOnPeriods.Any(a => a.SubscriptionId == c.SubscriptionId && a.AllocationId == c.AllocationId &&
                a.StartsAtUtc <= now && now < a.EndsAtUtc && (a.SupersededAtUtc == null || now < a.SupersededAtUtc) &&
                a.Features.Any(f => f.Code == PracticeAddOnCatalog.Scheduling && f.AccessLevel == FeatureAccessLevel.Full)))
        .Select(c => c.PracticeId);
}

using Microsoft.EntityFrameworkCore.ChangeTracking;
using System.Text.Json;
using BuildingBlock.Domain.EntitiesHelper;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Reporting;
using Wasla.Domain.Doctors;
using Wasla.Domain.Practices;
using Wasla.Domain.Reporting;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

public sealed partial class WaslaDbContext
{
    public async Task<int> ReconcileReportingPoliciesAsync(IReadOnlyList<Guid> practiceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(practiceIds);
        if (ChangeTracker.HasChanges()) throw new InvalidOperationException("Policy reconciliation requires a clean unit of work.");
        if (practiceIds.Count > 100) throw new ArgumentOutOfRangeException(nameof(practiceIds), "A policy reconciliation batch is limited to 100 practices.");
        await using var transaction = Database.CurrentTransaction == null ? await Database.BeginTransactionAsync(ct) : null;
        await CaptureReportingPoliciesAsync(practiceIds.Distinct().Order().ToArray(), ct);
        var count = ChangeTracker.Entries<PracticeReportingPolicySnapshot>().Count(e => e.State == EntityState.Added);
        await SaveChangesAsync(ct); if (transaction != null) await transaction.CommitAsync(ct); return count;
    }
    private static Guid[] ChangedReportingPractices(EntityEntry[] changes) => changes
        .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted &&
            e.Entity is DoctorPractice or DoctorPracticeConfiguration or DoctorPracticeSchedulePeriod or
                DoctorPracticeScheduleException or DoctorPracticeSegment or DoctorPracticeVisitType)
        .Select(e => e.Entity is DoctorPractice practice ? practice.Id : (Guid)e.Property("DoctorPracticeId").CurrentValue!)
        .Distinct().Order().ToArray();

    private async Task CaptureReportingPoliciesAsync(Guid[] practiceIds, CancellationToken ct)
    {
        if (practiceIds.Length == 0) return;
        var automatic = ChangeTracker.AutoDetectChangesEnabled;
        // Every policy reads the same unit-of-work state. Detect once instead of
        // rescanning the entire graph for every typed Entries call per practice.
        if (automatic) ChangeTracker.DetectChanges();
        ChangeTracker.AutoDetectChangesEnabled = false;
        try { await CaptureReportingPoliciesCoreAsync(practiceIds, ct); }
        finally { ChangeTracker.AutoDetectChangesEnabled = automatic; }
    }
    private async Task CaptureReportingPoliciesCoreAsync(Guid[] practiceIds, CancellationToken ct)
    {
        foreach (var batch in practiceIds.Chunk(100))
            await CaptureReportingPolicyBatchAsync(batch, ct);
    }

    private async Task CaptureReportingPolicyBatchAsync(Guid[] practiceIds, CancellationToken ct)
    {
        if (Database.IsSqlServer())
        {
            foreach (var id in practiceIds)
            {
                var resource = $"Wasla:ReportingPolicy:{id:N}";
                await Database.ExecuteSqlInterpolatedAsync($"DECLARE @result int; EXEC @result = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=15000; IF @result < 0 THROW 51019, 'Reporting policy coordination is unavailable.', 1;", ct);
            }
        }

        var trackedPractices = ChangeTracker.Entries<DoctorPractice>().ToDictionary(e => e.Entity.Id);
        var missingPracticeIds = practiceIds.Where(id => !trackedPractices.ContainsKey(id)).ToArray();
        var persistedPractices = missingPracticeIds.Length == 0 ? new Dictionary<Guid, DoctorPractice>() :
            await DoctorPractices.AsNoTracking().Where(p => missingPracticeIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var practices = practiceIds.Select(id => trackedPractices.TryGetValue(id, out var entry)
                ? entry.State == EntityState.Deleted ? null : entry.Entity
                : persistedPractices.GetValueOrDefault(id))
            .OfType<DoctorPractice>().ToArray();
        if (practices.Length == 0) return;
        var configurationByPractice = await MergedReportingEntitiesAsync<DoctorPracticeConfiguration>(
            practices.Select(p => p.Id).ToArray(), ct);
        var configuredPractices = practices.Where(p => configurationByPractice.Contains(p.Id)).ToArray();
        if (configuredPractices.Length == 0) return;
        var ids = configuredPractices.Select(p => p.Id).ToArray();
        var periodsByPractice = await MergedReportingEntitiesAsync<DoctorPracticeSchedulePeriod>(ids, ct);
        var exceptionsByPractice = await MergedReportingEntitiesAsync<DoctorPracticeScheduleException>(ids, ct);
        var segmentsByPractice = await MergedReportingEntitiesAsync<DoctorPracticeSegment>(ids, ct);
        var typesByPractice = await MergedReportingEntitiesAsync<DoctorPracticeVisitType>(ids, ct);
        var owners = ChangeTracker.Entries<Doctor>().ToDictionary(e => e.Entity.Id, e => e.Entity.ApplicationUserId);
        var doctorIds = configuredPractices.Select(p => p.DoctorId).Distinct().Where(id => !owners.ContainsKey(id)).ToArray();
        if (doctorIds.Length > 0)
        {
            var persistedOwners = await Doctors.AsNoTracking().Where(d => doctorIds.Contains(d.Id))
                .Select(d => new { d.Id, d.ApplicationUserId }).ToArrayAsync(ct);
            foreach (var owner in persistedOwners)
                owners.Add(owner.Id, owner.ApplicationUserId);
        }
        var snapshots = Set<PracticeReportingPolicySnapshot>().AsNoTracking();
        var latest = await snapshots.Where(s => ids.Contains(s.PracticeId) &&
                !snapshots.Any(other => other.PracticeId == s.PracticeId && other.RevisionNumber > s.RevisionNumber))
            .ToDictionaryAsync(s => s.PracticeId, ct);
        var pending = ChangeTracker.Entries<PracticeReportingPolicySnapshot>().Where(e => e.State == EntityState.Added)
            .ToLookup(e => e.Entity.PracticeId, e => e.Entity.RevisionNumber);

        foreach (var practice in configuredPractices)
        {
            var id = practice.Id;
            var configuration = configurationByPractice[id].SingleOrDefault();
            if (configuration is null) continue;
            var policy = new PracticeReportingPolicy(id, practice.DoctorId, owners[practice.DoctorId], practice.IsActive, configuration.TimeZoneId,
                configuration.MaximumDailyPatients, periodsByPractice[id].OrderBy(p => p.Id).Select(p => new ReportingSchedulePeriod(p.Id, p.DayOfWeek, p.StartTime, p.EndTime, p.SlotDurationMinutes)).ToArray(),
                exceptionsByPractice[id].OrderBy(e => e.Id).Select(e => new ReportingScheduleOverride(e.Id, e.Date, e.Type, e.StartTime, e.EndTime, e.SlotDurationMinutes)).ToArray(),
                segmentsByPractice[id].OrderBy(s => s.Id).Select(s => new ReportingSegmentPolicy(s.Id, s.IsActive, s.ReservedDailyQuota)).ToArray(),
                typesByPractice[id].OrderBy(t => t.Id).Select(t => new ReportingVisitTypePolicy(t.Id, t.IsActive)).ToArray());
            var json = JsonSerializer.Serialize(policy);
            var last = latest.GetValueOrDefault(id);
            if (last?.PolicyJson == json) continue;
            var revision = Math.Max(last?.RevisionNumber ?? 0, pending[id].DefaultIfEmpty(0).Max()) + 1;
            Set<PracticeReportingPolicySnapshot>().Add(new(Guid.NewGuid(), practice.DoctorId, id, revision, json, reportingClock?.UtcNow ?? DateTime.UtcNow));
        }
    }
    private async Task<ILookup<Guid, TEntity>> MergedReportingEntitiesAsync<TEntity>(Guid[] practiceIds, CancellationToken ct) where TEntity : Entity<Guid>
    {
        var rows = (await Set<TEntity>().AsNoTracking()
            .Where(e => practiceIds.Contains(EF.Property<Guid>(e, "DoctorPracticeId")))
            .Select(e => new { PracticeId = EF.Property<Guid>(e, "DoctorPracticeId"), Entity = e })
            .ToArrayAsync(ct)).ToDictionary(e => (e.PracticeId, e.Entity.Id), e => e.Entity);
        var scope = practiceIds.ToHashSet();
        foreach (var entry in ChangeTracker.Entries<TEntity>())
        {
            var practiceId = (Guid)entry.Property("DoctorPracticeId").CurrentValue!;
            if (!scope.Contains(practiceId)) continue;
            var key = (practiceId, entry.Entity.Id);
            if (entry.State == EntityState.Deleted) rows.Remove(key);
            else if (entry.State is EntityState.Added or EntityState.Modified) rows[key] = entry.Entity;
        }
        return rows.ToLookup(e => e.Key.PracticeId, e => e.Value);
    }
}

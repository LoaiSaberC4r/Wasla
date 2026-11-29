using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Subscriptions;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

public sealed partial class SubscriptionDataStore
{
    public async Task<IReadOnlyList<PracticeAddOnPeriod>> AddOnPeriodsAsync(Guid? practiceId, Guid? subscriptionId, CancellationToken ct)
    {
        if (practiceId is null && subscriptionId is null) throw new ArgumentException("An add-on scope is required.");
        var query = db.PracticeAddOnPeriods.AsQueryable();
        if (practiceId.HasValue)
            query = query.Where(p => db.PracticeSubscriptionAllocations.Any(a => a.Id == p.AllocationId && a.DoctorPracticeId == practiceId));
        if (subscriptionId.HasValue)
            query = query.Where(p => p.SubscriptionId == subscriptionId);
        return await query.Include(p => p.Features).OrderByDescending(p => p.StartsAtUtc).ThenBy(p => p.Id).ToArrayAsync(ct);
    }

    public Task<PracticeAddOnRequest?> AddOnRequestAsync(Guid id, CancellationToken ct) =>
        db.PracticeAddOnRequests.SingleOrDefaultAsync(x => x.Id == id, ct);
    public Task<Guid?> AddOnRequestDoctorIdAsync(Guid id, CancellationToken ct) =>
        db.PracticeAddOnRequests.AsNoTracking().Where(x => x.Id == id).Select(x => (Guid?)x.DoctorId).SingleOrDefaultAsync(ct);

    public async Task<(IReadOnlyList<PracticeAddOnRequest> Items, int Total)> AddOnRequestsAsync(Guid? doctorId, Guid? practiceId,
        PracticeAddOnRequestStatus? status, int page, int size, CancellationToken ct)
    {
        var query = db.PracticeAddOnRequests.AsNoTracking();
        if (doctorId.HasValue) query = query.Where(r => r.DoctorId == doctorId);
        if (practiceId.HasValue) query = query.Where(r => r.PracticeId == practiceId);
        if (status.HasValue) query = query.Where(r => r.Status == status);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(r => r.CreatedOnUtc).ThenBy(r => r.Id).Skip((page - 1) * size).Take(size).ToArrayAsync(ct);
        return (items, total);
    }

    public async Task<IReadOnlyList<PracticeAddOnCredit>> AddOnCreditsAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken ct) =>
        await db.PracticeAddOnCredits.AsNoTracking().Where(c => sourceIds.Contains(c.Id)).ToArrayAsync(ct);

    public Task<Guid?> TransferDoctorIdAsync(Guid id, CancellationToken ct) =>
        db.PracticeAddOnTransfers.AsNoTracking().Where(x => x.Id == id).Select(x => (Guid?)x.DoctorId).SingleOrDefaultAsync(ct);

    public Task<PracticeAddOnTransfer?> AddOnTransferAsync(Guid id, CancellationToken ct) =>
        db.PracticeAddOnTransfers.SingleOrDefaultAsync(x => x.Id == id, ct);

    public Task<PracticeAddOnTransfer?> PendingAddOnTransferAsync(Guid practiceId, CancellationToken ct) =>
        db.PracticeAddOnTransfers.SingleOrDefaultAsync(r => r.PracticeId == practiceId && r.Status == PracticeAddOnTransferStatus.PendingPayment, ct);

    public async Task<(IReadOnlyList<PracticeAddOnTransfer> Items, int Total)> AddOnTransfersAsync(Guid? doctorId, DateTime? pendingAt, int page, int size, CancellationToken ct)
    {
        var query = db.PracticeAddOnTransfers.AsNoTracking();
        if (doctorId.HasValue) query = query.Where(r => r.DoctorId == doctorId);
        if (pendingAt is { } now) query = query.Where(r => r.Status == PracticeAddOnTransferStatus.PendingPayment &&
            (r.QuoteExpiresAtUtc == null || r.QuoteExpiresAtUtc > now) &&
            db.PracticeSubscriptionAllocations.Any(a => a.Id == r.SourceAllocationId && a.ReleasedAtUtc == null));
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(r => r.CreatedOnUtc).ThenBy(r => r.Id).Skip((page - 1) * size).Take(size).ToArrayAsync(ct);
        return (items, total);
    }
}

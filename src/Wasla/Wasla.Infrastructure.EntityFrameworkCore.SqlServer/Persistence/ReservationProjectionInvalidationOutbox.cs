using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Reservations;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class ReservationProjectionInvalidationOutbox(
    WaslaDbContext dbContext,
    IDateTimeProvider clock)
    : IReservationProjectionInvalidationOutbox
{
    public async Task QueueAsync(
        QueueReservationProjectionInvalidation invalidation,
        CancellationToken cancellationToken = default)
    {
        var exists = dbContext.ReservationProjectionInvalidations.Local.Any(
                         item => item.IdempotencyKey == invalidation.IdempotencyKey) ||
                     await dbContext.ReservationProjectionInvalidations.AsNoTracking().AnyAsync(
                         item => item.IdempotencyKey == invalidation.IdempotencyKey,
                         cancellationToken);
        if (exists)
        {
            return;
        }

        dbContext.ReservationProjectionInvalidations.Add(new ReservationProjectionInvalidation(
            Guid.NewGuid(),
            invalidation.IdempotencyKey,
            invalidation.PracticeId,
            invalidation.DoctorId,
            invalidation.RefreshAvailability,
            invalidation.RefreshPopularity,
            EnsureUtc(clock.UtcNow), invalidation.BusinessDate, invalidation.PreviousBusinessDate, invalidation.FullPracticeRefresh));
    }

    public async Task QueueManyAsync(
        IReadOnlyCollection<QueueReservationProjectionInvalidation> invalidations,
        CancellationToken cancellationToken = default)
    {
        if (invalidations.Count == 0) return;

        var known = dbContext.ReservationProjectionInvalidations.Local
            .Select(item => item.IdempotencyKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in invalidations.Chunk(500))
        {
            var keys = batch.Select(item => item.IdempotencyKey).Distinct().ToArray();
            var storedKeys = await dbContext.ReservationProjectionInvalidations.AsNoTracking()
                .Where(item => keys.Contains(item.IdempotencyKey))
                .Select(item => item.IdempotencyKey).ToArrayAsync(cancellationToken);
            known.UnionWith(storedKeys);

            foreach (var item in batch)
                if (known.Add(item.IdempotencyKey))
                    dbContext.ReservationProjectionInvalidations.Add(new ReservationProjectionInvalidation(
                        Guid.NewGuid(), item.IdempotencyKey, item.PracticeId, item.DoctorId,
                        item.RefreshAvailability, item.RefreshPopularity, EnsureUtc(clock.UtcNow), item.BusinessDate, item.PreviousBusinessDate, item.FullPracticeRefresh));
        }
    }

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
}

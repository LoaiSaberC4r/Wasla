using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Domain.Practices;
using Wasla.Domain.Reservations;
using Wasla.Application.Features.Reservations;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class ReservationExpirationBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger<ReservationExpirationBackgroundService> logger)
    : BackgroundService
{
    private const int BatchSize = 100;
    private CandidateCursor? _cursor;
    private static readonly TimeSpan PollingInterval = TimeSpan.FromMinutes(5);
    private static readonly Action<ILogger, string, Exception?> BatchFailed =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(4700, nameof(BatchFailed)),
            "Reservation expiration batch failed with {ExceptionType}.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollingInterval);
        do
        {
            try
            {
                await ProcessBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                BatchFailed(logger, exception.GetType().Name, null);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task ProcessBatchAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<IDateTimeProvider>();
        var projectionOutbox = scope.ServiceProvider
            .GetRequiredService<IReservationProjectionInvalidationOutbox>();
        var nowUtc = EnsureUtc(clock.UtcNow);
        var after = _cursor;
        var candidatesQuery = dbContext.Reservations
            .Include(item => item.History).AsSplitQuery()
            .Where(item => item.Status == ReservationStatus.Active && item.ScheduledStartUtc < nowUtc &&
                dbContext.DoctorPracticeConfigurations.Any(config => config.DoctorPracticeId == item.DoctorPracticeId) &&
                !dbContext.PracticeOperationalDays.Any(day => day.DoctorPracticeId == item.DoctorPracticeId &&
                    day.BusinessDate == item.BusinessDate && (!day.EvidenceVerified || day.EndsAtUtc > nowUtc)));
        if (after is not null)
            candidatesQuery = candidatesQuery.Where(item => item.ScheduledStartUtc > after.ScheduledStartUtc ||
                item.ScheduledStartUtc == after.ScheduledStartUtc && item.Id.CompareTo(after.Id) > 0);
        var candidates = await candidatesQuery
            .OrderBy(item => item.ScheduledStartUtc).ThenBy(item => item.Id)
            .Take(BatchSize)
            .ToArrayAsync(cancellationToken);
        if (candidates.Length == 0)
        {
            _cursor = null;
            return;
        }

        var practiceIds = candidates.Select(item => item.DoctorPracticeId).Distinct().ToArray();
        var dates = candidates.Select(item => item.BusinessDate).Distinct().ToArray();
        var configurations = (await dbContext.DoctorPracticeConfigurations.AsNoTracking()
            .Where(item => practiceIds.Contains(item.DoctorPracticeId)).Select(item => item.DoctorPracticeId)
            .ToArrayAsync(cancellationToken)).ToHashSet();
        var observed = await dbContext.PracticeOperationalDays.AsNoTracking()
            .Where(item => practiceIds.Contains(item.DoctorPracticeId) && dates.Contains(item.BusinessDate))
            .Select(item => new { item.DoctorPracticeId, item.BusinessDate, item.EvidenceVerified, item.EndsAtUtc })
            .ToDictionaryAsync(item => (item.DoctorPracticeId, item.BusinessDate), cancellationToken);
        var inferredPractices = candidates.Where(item => !observed.ContainsKey((item.DoctorPracticeId, item.BusinessDate)))
            .Select(item => item.DoctorPracticeId).Distinct().ToArray();
        var periods = (inferredPractices.Length == 0 ? [] : await dbContext.DoctorPracticeSchedulePeriods.AsNoTracking()
            .Where(item => inferredPractices.Contains(item.DoctorPracticeId)).ToArrayAsync(cancellationToken))
            .ToLookup(item => item.DoctorPracticeId);
        var exceptions = (inferredPractices.Length == 0 ? [] : await dbContext.DoctorPracticeScheduleExceptions.AsNoTracking()
            .Where(item => inferredPractices.Contains(item.DoctorPracticeId) && dates.Contains(item.Date)).ToArrayAsync(cancellationToken))
            .ToLookup(item => item.DoctorPracticeId);
        var inferred = new Dictionary<(Guid PracticeId, DateOnly Date, string Zone), bool>();
        var invalidations = new List<QueueReservationProjectionInvalidation>();

        foreach (var reservation in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!configurations.Contains(reservation.DoctorPracticeId)) continue;
            var dayScope = (reservation.DoctorPracticeId, reservation.BusinessDate);
            bool eligible;
            if (observed.TryGetValue(dayScope, out var day))
                eligible = day.EvidenceVerified && nowUtc >= day.EndsAtUtc;
            else
            {
                var key = (dayScope.DoctorPracticeId, dayScope.BusinessDate, reservation.TimeZoneIdSnapshot);
                if (!inferred.TryGetValue(key, out eligible))
                {
                    eligible = HasInferredDayEnded(reservation, nowUtc, periods[dayScope.DoctorPracticeId], exceptions[dayScope.DoctorPracticeId]);
                    inferred.Add(key, eligible);
                }
            }

            if (eligible && reservation.Expire(nowUtc).IsSuccess)
                invalidations.Add(new($"reservation-expired:{reservation.Id:N}:{reservation.History.Last().Id:N}",
                    reservation.DoctorPracticeId, reservation.DoctorId, RefreshAvailability: true, RefreshPopularity: true, BusinessDate: reservation.BusinessDate));
        }

        if (invalidations.Count > 0)
        {
            await projectionOutbox.QueueManyAsync(invalidations, cancellationToken);
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Reconsider this page after wrapping. Other eligible pages can still progress.
            }
        }

        // Schedule-derived eligibility is evaluated in bounded pages. Wrap at the end so a row
        // that becomes eligible later can be reconsidered even when its scheduled time is older.
        var last = candidates[^1];
        _cursor = candidates.Length == BatchSize ? new(last.ScheduledStartUtc, last.Id) : null;
    }

    private static bool HasInferredDayEnded(Reservation reservation, DateTime nowUtc,
        IEnumerable<DoctorPracticeSchedulePeriod> periods, IEnumerable<DoctorPracticeScheduleException> exceptions)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(reservation.TimeZoneIdSnapshot, out var originalZone) &&
            reservation.BusinessDate < DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, originalZone)))
            return true;

        var effective = DoctorPracticeAvailabilityCalculator.GetEffectiveWorkingPeriods(reservation.BusinessDate, periods, exceptions);
        if (effective.Count == 0) return false;

        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(reservation.TimeZoneIdSnapshot);
        var localEnd = reservation.BusinessDate.ToDateTime(effective.Max(item => item.EndTime), DateTimeKind.Unspecified);
        return nowUtc >= TimeZoneInfo.ConvertTimeToUtc(localEnd, timeZone);
    }

    private sealed record CandidateCursor(DateTime ScheduledStartUtc, Guid Id);

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
}

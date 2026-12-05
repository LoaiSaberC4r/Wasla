using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.PublicDiscovery;
using Wasla.Domain.Practices;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class PublicDiscoveryRankingProjectionRefresher(
    WaslaDbContext dbContext,
    IDateTimeProvider clock,
    IPracticeReservationOccupancyReader occupancyReader,
    IPublicDoctorPopularityReader popularityReader)
    : IPublicDiscoveryRankingProjectionRefresher
{
    // A daily maintenance pass replenishes this well before the public 30-day horizon reaches it.
    internal const int ProjectionCoverageDays = 60;
    internal const int RefreshBatchSize = 100;

    public Task RefreshPracticesAsync(
        IReadOnlyCollection<Guid> practiceIds,
        CancellationToken cancellationToken) =>
        RefreshPracticesAsync(practiceIds, refreshDoctors: true, cancellationToken);

    private async Task RefreshPracticesAsync(
        IReadOnlyCollection<Guid> practiceIds,
        bool refreshDoctors,
        CancellationToken cancellationToken)
    {
        var ids = practiceIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        var practices = await (
            from practice in dbContext.DoctorPractices.AsNoTracking()
            join configuration in dbContext.DoctorPracticeConfigurations.AsNoTracking()
                on practice.Id equals configuration.DoctorPracticeId
            where ids.Contains(practice.Id)
            select new ProjectionPractice(
                practice.Id,
                practice.DoctorId,
                configuration.TimeZoneId,
                configuration.MaximumDailyPatients))
            .ToListAsync(cancellationToken);

        var periods = await dbContext.DoctorPracticeSchedulePeriods.AsNoTracking()
            .Where(item => ids.Contains(item.DoctorPracticeId))
            .ToListAsync(cancellationToken);
        var exceptions = await dbContext.DoctorPracticeScheduleExceptions.AsNoTracking()
            .Where(item => ids.Contains(item.DoctorPracticeId))
            .ToListAsync(cancellationToken);

        var nowUtc = EnsureUtc(clock.UtcNow);
        var windows = practices.ToDictionary(
            item => item.Id,
            item => LocalWindow(item.TimeZoneId, nowUtc));
        var occupancy = practices.Count == 0
            ? new Dictionary<(Guid, DateOnly), PracticeOccupancySnapshot>()
            : await occupancyReader.ReadAsync(
                practices.Select(item => item.Id).ToArray(),
                windows.Values.Min(item => item.Today),
                windows.Values.Max(item => item.ThroughDate),
                cancellationToken);

        var periodLookup = periods.ToLookup(item => item.DoctorPracticeId);
        var exceptionLookup = exceptions.ToLookup(item => item.DoctorPracticeId);
        var projected = new List<PublicPracticeAvailabilitySlot>();
        foreach (var practice in practices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = windows[practice.Id];
            var practicePeriods = periodLookup[practice.Id].ToArray();
            var practiceExceptions = exceptionLookup[practice.Id].ToLookup(item => item.Date);
            for (var offset = 0; offset < ProjectionCoverageDays; offset++)
            {
                var date = window.Today.AddDays(offset);
                var generated = DoctorPracticeAvailabilityCalculator.CalculateAvailableSlotStarts(
                    date,
                    practicePeriods,
                    practiceExceptions[date].ToArray());
                var dayOccupancy = occupancy.GetValueOrDefault(
                    (practice.Id, date), PracticeOccupancySnapshot.Empty);
                var effectiveCapacity = practice.MaximumDailyPatients.HasValue
                    ? Math.Min(generated.Count, practice.MaximumDailyPatients.Value)
                    : generated.Count;
                if (effectiveCapacity - dayOccupancy.TotalReservations <= 0)
                {
                    continue;
                }

                var localVisibility = date.AddDays(-(PublicDiscoveryPolicy.PublicBookingHorizonDays - 1))
                    .ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
                var visibleFromUtc = ToUtc(localVisibility, window.TimeZone);
                foreach (var time in generated.Where(item => !dayOccupancy.OccupiedSlots.Contains(item)))
                {
                    var localSlot = date.ToDateTime(time, DateTimeKind.Unspecified);
                    projected.Add(new PublicPracticeAvailabilitySlot(
                        practice.DoctorId,
                        practice.Id,
                        date,
                        time,
                        ToUtc(localSlot, window.TimeZone),
                        visibleFromUtc,
                        nowUtc));
                }
            }
        }

        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        if (dbContext.ChangeTracker.HasChanges()) await dbContext.SaveChangesAsync(cancellationToken);
        // Serialize reconciliation of overlapping projection keys, including gaps for new slots.
        var slots = dbContext.PublicPracticeAvailabilitySlots;
        var currentQuery = dbContext.Database.IsSqlServer() ?
            slots.FromSqlRaw("SELECT * FROM [PublicPracticeAvailabilitySlots] WITH (UPDLOCK, HOLDLOCK)") : slots;
        var current = await currentQuery.AsNoTracking().Where(item => ids.Contains(item.DoctorPracticeId))
            .ToDictionaryAsync(item => (item.DoctorPracticeId, item.LocalDate, item.LocalTime), cancellationToken);
        var inserted = new List<PublicPracticeAvailabilitySlot>();
        var removed = new List<PublicPracticeAvailabilitySlot>();
        foreach (var slot in projected)
        {
            if (current.Remove((slot.DoctorPracticeId, slot.LocalDate, slot.LocalTime), out var previous))
            {
                if (previous.DoctorId == slot.DoctorId && previous.SlotStartUtc == slot.SlotStartUtc &&
                    previous.VisibleFromUtc == slot.VisibleFromUtc && previous.IsAvailable == slot.IsAvailable)
                    continue;
                removed.Add(previous);
            }
            inserted.Add(slot);
        }
        removed.AddRange(current.Values);
        await DeleteSlotsAsync(removed, cancellationToken);

        // Disposable read-model rows have no clinical/audit behavior. Insert in
        // parameterized bounded batches instead of tracking them as aggregates.
        foreach (var batch in inserted.Chunk(100))
        {
            var values = new List<object>(batch.Length * 8); var rows = new List<string>(batch.Length);
            foreach (var slot in batch)
            {
                rows.Add(ParameterRow(values.Count, 8));
                values.AddRange([slot.DoctorId, slot.DoctorPracticeId, slot.LocalDate, slot.LocalTime,
                    slot.SlotStartUtc, slot.VisibleFromUtc, slot.IsAvailable, slot.RefreshedOnUtc]);
            }
            var sql = "INSERT INTO [PublicPracticeAvailabilitySlots] ([DoctorId],[DoctorPracticeId],[LocalDate],[LocalTime],[SlotStartUtc],[VisibleFromUtc],[IsAvailable],[RefreshedOnUtc]) VALUES " + string.Join(",", rows);
            await dbContext.Database.ExecuteSqlRawAsync(sql, values, cancellationToken);
        }

        if (refreshDoctors)
            await RefreshDoctorsAsync(practices.Select(item => item.DoctorId).Distinct().ToArray(), cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    private async Task DeleteSlotsAsync(List<PublicPracticeAvailabilitySlot> removed, CancellationToken ct)
    {
        if (!dbContext.Database.IsSqlServer())
        {
            foreach (var day in removed.GroupBy(slot => (slot.DoctorPracticeId, slot.LocalDate)))
            {
                var times = day.Select(slot => slot.LocalTime).ToArray();
                await dbContext.PublicPracticeAvailabilitySlots.Where(slot => slot.DoctorPracticeId == day.Key.DoctorPracticeId &&
                    slot.LocalDate == day.Key.LocalDate && times.Contains(slot.LocalTime)).ExecuteDeleteAsync(ct);
            }
            return;
        }

        foreach (var batch in removed.Chunk(100))
        {
            var values = new List<object>(batch.Length * 3);
            var rows = new List<string>(batch.Length);
            foreach (var slot in batch)
            {
                rows.Add(ParameterRow(values.Count, 3));
                values.AddRange([slot.DoctorPracticeId, slot.LocalDate, slot.LocalTime]);
            }
            var sql = "DELETE slot FROM [PublicPracticeAvailabilitySlots] AS slot JOIN (VALUES " + string.Join(",", rows) +
                ") AS removed([PracticeId],[LocalDate],[LocalTime]) ON slot.[DoctorPracticeId] = removed.[PracticeId]" +
                " AND slot.[LocalDate] = removed.[LocalDate] AND slot.[LocalTime] = removed.[LocalTime]";
            await dbContext.Database.ExecuteSqlRawAsync(sql, values, ct);
        }
    }

    public async Task RefreshDoctorsAsync(
        IReadOnlyCollection<Guid> doctorIds,
        CancellationToken cancellationToken)
    {
        var ids = doctorIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        var nowUtc = EnsureUtc(clock.UtcNow);
        var popularity = await popularityReader.ReadSuccessfulReservationCountsAsync(
            ids,
            nowUtc.AddDays(-90),
            cancellationToken);
        var existing = await dbContext.PublicDoctorSearchRanks
            .Where(item => ids.Contains(item.DoctorId))
            .ToDictionaryAsync(item => item.DoctorId, cancellationToken);
        foreach (var doctorId in ids)
        {
            var score = popularity.GetValueOrDefault(doctorId);
            if (existing.TryGetValue(doctorId, out var rank))
            {
                rank.Refresh(score, nowUtc);
            }
            else
            {
                dbContext.PublicDoctorSearchRanks.Add(
                    new PublicDoctorSearchRank(doctorId, score, nowUtc));
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task RefreshAllAsync(CancellationToken cancellationToken)
    {
        var practiceIds = await dbContext.DoctorPractices.AsNoTracking()
            .OrderBy(item => item.Id)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        foreach (var batch in practiceIds.Chunk(RefreshBatchSize))
        {
            await RefreshPracticesAsync(batch, refreshDoctors: false, cancellationToken);
        }

        var doctorIds = await dbContext.Doctors.AsNoTracking()
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        foreach (var batch in doctorIds.Chunk(RefreshBatchSize))
            await RefreshDoctorsAsync(batch, cancellationToken);
    }

    private static string ParameterRow(int start, int count) =>
        "(" + string.Join(",", Enumerable.Range(start, count).Select(index =>
            "{" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}")) + ")";

    private static ProjectionWindow LocalWindow(string timeZoneId, DateTime nowUtc)
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(new DateTimeOffset(nowUtc), timeZone);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        return new ProjectionWindow(
            today,
            today.AddDays(ProjectionCoverageDays - 1),
            timeZone);
    }

    private static DateTime ToUtc(DateTime localDateTime, TimeZoneInfo timeZone)
        => new DateTimeOffset(localDateTime, timeZone.GetUtcOffset(localDateTime)).UtcDateTime;

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    private sealed record ProjectionPractice(
        Guid Id,
        Guid DoctorId,
        string TimeZoneId,
        int? MaximumDailyPatients);

    private sealed record ProjectionWindow(
        DateOnly Today,
        DateOnly ThroughDate,
        TimeZoneInfo TimeZone);
}

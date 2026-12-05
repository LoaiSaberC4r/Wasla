using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.PublicDiscovery;
using Wasla.Domain.Common;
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
        RefreshPracticesAsync(practiceIds, null, refreshDoctors: true, practiceLocksHeld: false, cancellationToken);

    public Task RefreshPracticeDatesAsync(IReadOnlyDictionary<Guid, IReadOnlyCollection<DateOnly>> practiceDates,
        CancellationToken cancellationToken) =>
        RefreshPracticesAsync(practiceDates.Keys.ToArray(), practiceDates, refreshDoctors: true, practiceLocksHeld: false, cancellationToken);

    public async Task RefreshAffectedAsync(IReadOnlyCollection<Guid> fullPractices,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<DateOnly>> dates, IReadOnlyCollection<Guid> affectedDoctors,
        CancellationToken cancellationToken)
    {
        if (fullPractices.Count == 0 && dates.Count == 0 && affectedDoctors.Count == 0) return;
        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        var ids = fullPractices.Concat(dates.Keys).Distinct().ToArray();
        if (ids.Length > 0) await AcquirePracticeRefreshLocksAsync(ids, cancellationToken);
        await RefreshPracticesAsync(fullPractices, null, refreshDoctors: false, practiceLocksHeld: true, cancellationToken);
        await RefreshPracticesAsync(dates.Keys.ToArray(), dates, refreshDoctors: false, practiceLocksHeld: true, cancellationToken);
        await RefreshDoctorsAsync(affectedDoctors, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public Task AcquirePracticeRefreshLockAsync(Guid practiceId, CancellationToken cancellationToken) =>
        AcquirePracticeRefreshLocksAsync([practiceId], cancellationToken);

    private Task AcquirePracticeRefreshLocksAsync(Guid[] practiceIds, CancellationToken ct)
    {
        if (dbContext.Database.CurrentTransaction is null || !dbContext.Database.IsSqlServer()) return Task.CompletedTask;
        var resources = System.Text.Json.JsonSerializer.Serialize(practiceIds.Order().Select(id => $"Wasla:PublicAvailability:{id:N}"));
        return dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @resource nvarchar(255), @rc int;
            DECLARE practice_locks CURSOR LOCAL FAST_FORWARD FOR
                SELECT [value] FROM OPENJSON({resources}) ORDER BY CONVERT(int, [key]);
            OPEN practice_locks;
            FETCH NEXT FROM practice_locks INTO @resource;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                EXEC @rc = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=15000;
                IF @rc < 0 THROW 51021, 'Public availability refresh coordination is unavailable.', 1;
                FETCH NEXT FROM practice_locks INTO @resource;
            END;
            CLOSE practice_locks;
            DEALLOCATE practice_locks;
            """, ct);
    }

    private async Task RefreshPracticesAsync(
        IReadOnlyCollection<Guid> practiceIds,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<DateOnly>>? practiceDates,
        bool refreshDoctors,
        bool practiceLocksHeld,
        CancellationToken cancellationToken)
    {
        var ids = practiceIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        // Source reads and writes share the same lock. Schedule/configuration writers acquire
        // it before their first save so the refresher can never publish an older calculation last.
        if (!practiceLocksHeld) await AcquirePracticeRefreshLocksAsync(ids, cancellationToken);
        if (dbContext.ChangeTracker.HasChanges()) await dbContext.SaveChangesAsync(cancellationToken);

        var dates = practiceDates?.Values.SelectMany(values => values).Distinct().ToArray();
        var practices = await (
            from practice in dbContext.DoctorPractices.AsNoTracking()
            join configuration in dbContext.DoctorPracticeConfigurations.AsNoTracking()
                on practice.Id equals configuration.DoctorPracticeId
            join doctor in dbContext.Doctors.AsNoTracking() on practice.DoctorId equals doctor.Id
            join account in dbContext.ApplicationUsers.AsNoTracking() on doctor.ApplicationUserId equals account.Id
            where ids.Contains(practice.Id) && practice.IsActive && doctor.ApprovalStatus == DoctorApprovalStatus.Approved && account.IsActive
            select new ProjectionPractice(
                practice.Id,
                practice.DoctorId,
                configuration.TimeZoneId,
                configuration.MaximumDailyPatients))
            .ToListAsync(cancellationToken);

        var periods = await dbContext.DoctorPracticeSchedulePeriods.AsNoTracking()
            .Where(item => ids.Contains(item.DoctorPracticeId))
            .ToListAsync(cancellationToken);
        var exceptionQuery = dbContext.DoctorPracticeScheduleExceptions.AsNoTracking()
            .Where(item => ids.Contains(item.DoctorPracticeId));
        if (dates is not null)
            exceptionQuery = exceptionQuery.Where(item => dates.Contains(item.Date));
        var exceptions = await exceptionQuery.ToListAsync(cancellationToken);

        var nowUtc = EnsureUtc(clock.UtcNow);
        var windows = practices.ToDictionary(
            item => item.Id,
            item => LocalWindow(item.TimeZoneId, nowUtc));
        var occupancy = new Dictionary<(Guid PracticeId, DateOnly Date), PracticeOccupancySnapshot>();
        if (practiceDates is null && practices.Count != 0)
        {
            var all = await occupancyReader.ReadAsync(practices.Select(item => item.Id).ToArray(),
                windows.Values.Min(item => item.Today), windows.Values.Max(item => item.ThroughDate), cancellationToken);
            foreach (var entry in all) occupancy.Add(entry.Key, entry.Value);
        }
        else if (practiceDates is not null)
        {
            var affected = practices.SelectMany(practice => practiceDates[practice.Id]
                    .Where(date => date >= windows[practice.Id].Today && date <= windows[practice.Id].ThroughDate)
                    .Distinct().Select(date => (date, practice.Id))).ToLookup(item => item.date, item => item.Id);
            foreach (var day in affected.OrderBy(group => group.Key))
            {
                var rows = await occupancyReader.ReadAsync(day.ToArray(), day.Key, day.Key, cancellationToken);
                foreach (var entry in rows) occupancy.Add(entry.Key, entry.Value);
            }
        }

        var periodLookup = periods.ToLookup(item => item.DoctorPracticeId);
        var exceptionLookup = exceptions.ToLookup(item => item.DoctorPracticeId);
        var projected = new List<PublicPracticeAvailabilitySlot>();
        foreach (var practice in practices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = windows[practice.Id];
            var practicePeriods = periodLookup[practice.Id].ToArray();
            var practiceExceptions = exceptionLookup[practice.Id].ToLookup(item => item.Date);
            var calculationDates = practiceDates is null
                ? Enumerable.Range(0, ProjectionCoverageDays).Select(offset => window.Today.AddDays(offset))
                : practiceDates[practice.Id].Where(date => date >= window.Today && date <= window.ThroughDate).Distinct();
            foreach (var date in calculationDates)
            {
                cancellationToken.ThrowIfCancellationRequested();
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

        var currentQuery = dbContext.PublicPracticeAvailabilitySlots.AsNoTracking()
            .Where(item => ids.Contains(item.DoctorPracticeId));
        if (dates is not null)
            currentQuery = currentQuery.Where(item => dates.Contains(item.LocalDate));
        var currentRows = await currentQuery.ToArrayAsync(cancellationToken);
        var current = currentRows.Where(item => practiceDates is null || practiceDates[item.DoctorPracticeId].Contains(item.LocalDate))
            .ToDictionary(item => (item.DoctorPracticeId, item.LocalDate, item.LocalTime));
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

        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        var ranks = dbContext.PublicDoctorSearchRanks;
        var query = dbContext.Database.IsSqlServer()
            ? ranks.FromSqlRaw("SELECT * FROM [PublicDoctorSearchRanks] WITH (UPDLOCK, HOLDLOCK)") : ranks;
        var existing = await query.Where(item => ids.Contains(item.DoctorId))
            .ToDictionaryAsync(item => item.DoctorId, cancellationToken);
        var nowUtc = EnsureUtc(clock.UtcNow);
        var popularity = await popularityReader.ReadSuccessfulReservationCountsAsync(
            ids, nowUtc.AddDays(-90), cancellationToken);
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
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public async Task RefreshAllAsync(CancellationToken cancellationToken)
    {
        var practiceIds = await dbContext.DoctorPractices.AsNoTracking()
            .OrderBy(item => item.Id)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        foreach (var batch in practiceIds.Chunk(RefreshBatchSize))
        {
            await RefreshPracticesAsync(batch, null, refreshDoctors: false, practiceLocksHeld: false, cancellationToken);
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

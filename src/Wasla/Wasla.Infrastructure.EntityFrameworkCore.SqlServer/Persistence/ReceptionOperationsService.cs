using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Operations;
using Wasla.Application.Features.Reporting;
using Wasla.Domain.Operations;
using Wasla.Domain.Reservations;
using Wasla.Domain.Security;
using Wasla.Domain.Tickets;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class ReceptionOperationsService(WaslaDbContext db, IReportingAccessGuard guard,
    IDateTimeProvider clock, IKpiDefinitionRegistry registry) : IReceptionOperationsService
{
    public async Task<Result<ReportPage<WorklistItem>>> WorklistAsync(Guid practiceId, WorklistFilter f, CancellationToken ct)
    {
        var access = await guard.AuthorizeAsync(ReportActor.Reception, Phase18PermissionNames.ReceptionDashboard, practiceId, null, ct);
        if (access.IsFailure) return Result<ReportPage<WorklistItem>>.Fail(access.Errors);
        if (f.PageNumber is < 1 or > 1_000_000 || f.PageSize is < 1 or > 100 || f.Category is { } category && !Enum.IsDefined(category) ||
            f.ReservationStatus is { } rs && !Enum.IsDefined(rs) || f.TicketStatus is { } ts && !Enum.IsDefined(ts))
            return Result<ReportPage<WorklistItem>>.Fail(ReportingErrors.InvalidFilter);
        var practices = await LoadPracticesAsync([practiceId], access.Value.ActorId, ct);
        var practice = practices[practiceId];
        var now = clock.UtcNow;
        var today = OperationalKpiCalculator.LocalDate(now, practice.TimeZoneId);
        var date = f.BusinessDate ?? today;
        if (date == DateOnly.MinValue || date == DateOnly.MaxValue) return Result<ReportPage<WorklistItem>>.Fail(ReportingErrors.InvalidFilter);
        var handovers = Can(practice, access.Value, Phase18PermissionNames.HandoverView);
        if (f.Category == WorklistCategory.OpenHandover && !handovers)
            return Result<ReportPage<WorklistItem>>.Fail(ReportingErrors.Denied);

        var query = WorklistRows([practiceId], handovers ? [practiceId] : [], date, now, f);
        var total = await query.LongCountAsync(ct);
        var page = await query.OrderBy(r => r.OccurredAtUtc).ThenBy(r => r.Id.ToString()).ThenBy(r => r.Source)
            .Skip((f.PageNumber - 1) * f.PageSize).Take(f.PageSize).ToArrayAsync(ct);
        return Result<ReportPage<WorklistItem>>.Ok(new(
            page.Select(row => Map(row, practice, access.Value, date, today, now)).ToArray(), total, f.PageNumber, f.PageSize,
            Warnings: handovers ? ["Operations.ActionsAreRevalidatedByExistingWorkflow"]
                : ["Operations.ActionsAreRevalidatedByExistingWorkflow", "Handovers.UnavailableForCurrentDelegation"]));
    }

    public async Task<Result<ReceptionAttentionResponse>> AttentionAsync(Guid? practiceId, CancellationToken ct)
    {
        var access = await guard.AuthorizeAsync(ReportActor.Reception, Phase18PermissionNames.ReceptionDashboard, practiceId, null, ct);
        if (access.IsFailure) return Result<ReceptionAttentionResponse>.Fail(access.Errors);
        var practiceIds = access.Value.PracticeIds.ToArray();
        var scopes = new Dictionary<Guid, ReportScope>();
        foreach (var id in practiceIds)
        {
            // A multi-practice commercial grant can differ from a grant for a particular practice.
            var scoped = await guard.AuthorizeAsync(ReportActor.Reception, Phase18PermissionNames.ReceptionDashboard, id, null, ct);
            if (scoped.IsFailure) return Result<ReceptionAttentionResponse>.Fail(scoped.Errors);
            scopes.Add(id, scoped.Value);
        }

        var practices = await LoadPracticesAsync(practiceIds, access.Value.ActorId, ct);
        var now = clock.UtcNow;
        var dates = practiceIds.ToDictionary(id => id, id => OperationalKpiCalculator.LocalDate(now, practices[id].TimeZoneId));
        var order = practiceIds.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        List<WorklistRow> candidates = [];
        long total = 0;
        foreach (var day in practiceIds.GroupBy(id => dates[id]))
        foreach (var ids in day.Chunk(200))
        {
            var visibleHandovers = ids.Where(id => Can(practices[id], scopes[id], Phase18PermissionNames.HandoverView)).ToArray();
            var rows = WorklistRows(ids, visibleHandovers, day.Key, now, new(PageSize: 100));
            total += await rows.LongCountAsync(ct);
            // The public ordering breaks timestamp ties by the original practice order.
            // Read the boundary ties so those rows can be merged in exactly that order.
            var lastTime = await rows.OrderBy(row => row.OccurredAtUtc).Skip(99)
                .Select(row => (DateTime?)row.OccurredAtUtc).FirstOrDefaultAsync(ct);
            if (lastTime.HasValue) rows = rows.Where(row => row.OccurredAtUtc <= lastTime.Value);
            candidates.AddRange(await rows.ToArrayAsync(ct));
        }

        var items = candidates.OrderBy(row => row.OccurredAtUtc).ThenBy(row => order[row.PracticeId])
            .ThenBy(row => row.Id).ThenBy(row => row.Source).Take(100)
            .Select(row => Map(row, practices[row.PracticeId], scopes[row.PracticeId], dates[row.PracticeId], dates[row.PracticeId], now))
            .ToArray();
        var kpis = new OperationalKpiCalculator(registry);
        var handoverAccess = await guard.AuthorizeAsync(ReportActor.Reception, Phase18PermissionNames.HandoverView, practiceId, null, ct);
        var handoversAvailable = handoverAccess.IsSuccess && practiceIds.All(p => handoverAccess.Value.PracticeIds.Contains(p));
        var open = handoversAvailable ? await db.Set<ReceptionHandover>().AsNoTracking().CountAsync(h =>
            handoverAccess.Value.PracticeIds.Contains(h.DoctorPracticeId) && h.Status != HandoverStatus.Closed, ct) : 0;
        var page = new ReportPage<WorklistItem>(items, total, 1, 100);
        return Result<ReceptionAttentionResponse>.Ok(new(clock.UtcNow, [handoversAvailable ? kpis.Count("OpenHandovers", open)
                : kpis.Missing("OpenHandovers", ReportDataStatus.NotAvailable, "Handovers.UnavailableForCurrentDelegation")], page,
            handoversAvailable ? ["Operations.QueueAttentionIsAnOperationalSignalNotAnSla"]
                : ["Operations.QueueAttentionIsAnOperationalSignalNotAnSla", "Handovers.UnavailableForCurrentDelegation"]));
    }

    private async Task<Dictionary<Guid, WorklistPractice>> LoadPracticesAsync(Guid[] practiceIds, Guid actorId, CancellationToken ct)
    {
        var result = new Dictionary<Guid, WorklistPractice>();
        foreach (var ids in practiceIds.Chunk(200))
        {
            var configurations = await (from practice in db.DoctorPractices.AsNoTracking()
                join config in db.DoctorPracticeConfigurations.AsNoTracking() on practice.Id equals config.DoctorPracticeId
                where ids.Contains(practice.Id)
                select new { practice.Id, practice.IsActive, config.TimeZoneId, config.CheckInOpenBeforeMinutes }).ToArrayAsync(ct);
            var permissions = await (from a in db.ReceptionPracticeAssignments.AsNoTracking()
                join r in db.Receptions.AsNoTracking() on a.ReceptionId equals r.Id
                join delegated in db.ReceptionPracticeAssignmentPermissions.AsNoTracking() on a.Id equals delegated.AssignmentId
                join permission in db.Permissions.AsNoTracking() on delegated.PermissionId equals permission.Id
                where ids.Contains(a.DoctorPracticeId) && a.IsActive && r.ApplicationUserId == actorId
                select new { a.DoctorPracticeId, permission.Name }).ToArrayAsync(ct);
            var byPractice = permissions.ToLookup(row => row.DoctorPracticeId, row => row.Name);
            foreach (var configuration in configurations)
                result.Add(configuration.Id, new(configuration.IsActive, configuration.TimeZoneId, configuration.CheckInOpenBeforeMinutes,
                    byPractice[configuration.Id].ToHashSet(StringComparer.Ordinal)));
        }
        return result;
    }

    private IQueryable<WorklistRow> WorklistRows(Guid[] practices, Guid[] handoverPractices, DateOnly date, DateTime now, WorklistFilter f)
    {
        var reservations = from r in db.Reservations.AsNoTracking()
            join p in db.Patients.AsNoTracking() on r.PatientId equals p.Id
            join config in db.DoctorPracticeConfigurations.AsNoTracking() on r.DoctorPracticeId equals config.DoctorPracticeId
            where practices.Contains(r.DoctorPracticeId) && r.BusinessDate == date &&
                (r.Status == ReservationStatus.Active || r.Status == ReservationStatus.NoShow) &&
                (f.SegmentId == null || r.SegmentId == f.SegmentId) && (f.VisitTypeId == null || r.VisitTypeId == f.VisitTypeId) &&
                (f.ReservationStatus == null || r.Status == f.ReservationStatus)
            select new WorklistRow
            {
                Id = r.Id, PracticeId = r.DoctorPracticeId, Source = WorklistSource.Reservation, Status = (int)r.Status,
                Category = r.Status == ReservationStatus.NoShow ? WorklistCategory.ReservationNoShow
                    : now > r.ScheduledStartUtc.AddMinutes(config.CheckInGracePeriodMinutes) ? WorklistCategory.LateArrival
                    : r.ScheduledStartUtc > now ? WorklistCategory.UpcomingBooking : WorklistCategory.AwaitingCheckIn,
                OccurredAtUtc = r.ScheduledStartUtc, Reference = r.ReservationReference, Number = 0, PatientId = r.PatientId,
                NameAr = p.NameAr, NameEn = p.NameEn,
                HasRelated = db.Tickets.Any(t => t.PatientId == r.PatientId && t.DoctorPracticeId == r.DoctorPracticeId &&
                    (t.Status == TicketStatus.Waiting || t.Status == TicketStatus.Called || t.Status == TicketStatus.InProgress))
            };
        var tickets = from t in db.Tickets.AsNoTracking()
            join p in db.Patients.AsNoTracking() on t.PatientId equals p.Id
            where practices.Contains(t.DoctorPracticeId) && t.BusinessDate == date &&
                (t.Status == TicketStatus.Waiting || t.Status == TicketStatus.Called || t.Status == TicketStatus.InProgress || t.Status == TicketStatus.NoShow) &&
                (f.SegmentId == null || t.SegmentId == f.SegmentId) && (f.VisitTypeId == null || t.VisitTypeId == f.VisitTypeId) &&
                (f.TicketStatus == null || t.Status == f.TicketStatus)
            select new WorklistRow
            {
                Id = t.Id, PracticeId = t.DoctorPracticeId, Source = WorklistSource.Ticket, Status = (int)t.Status,
                Category = t.Status == TicketStatus.NoShow ? WorklistCategory.TicketNoShow : WorklistCategory.QueueAttention,
                OccurredAtUtc = t.CheckInTimeUtc, Reference = null, Number = t.TicketNumber, PatientId = t.PatientId,
                NameAr = p.NameAr, NameEn = p.NameEn, HasRelated = db.Refunds.Any(r => r.TicketId == t.Id)
            };
        var rows = reservations.Concat(tickets);
        if (handoverPractices.Length > 0)
        {
            rows = rows.Concat(db.Set<ReceptionHandover>().AsNoTracking()
                .Where(h => handoverPractices.Contains(h.DoctorPracticeId) && h.Status != HandoverStatus.Closed)
                .Select(h => new WorklistRow
                {
                    Id = h.Id, PracticeId = h.DoctorPracticeId, Source = WorklistSource.Handover, Status = (int)h.Status,
                    Category = WorklistCategory.OpenHandover, OccurredAtUtc = h.CreatedOnUtc, Reference = null, Number = 0,
                    PatientId = null, NameAr = null, NameEn = null, HasRelated = false
                }));
        }
        return f.Category is { } category ? rows.Where(row => row.Category == category) : rows;
    }

    private static WorklistItem Map(WorklistRow row, WorklistPractice practice, ReportScope scope, DateOnly date, DateOnly today, DateTime now)
    {
        bool Allowed(string code) => Can(practice, scope, code);
        var practiceId = row.PracticeId;
        var label = Label(row.Category);
        var occurredAt = DateTime.SpecifyKind(row.OccurredAtUtc, DateTimeKind.Utc);
        var canActToday = practice.IsActive && date == today;
        if (row.Source == WorklistSource.Reservation)
        {
            var status = (ReservationStatus)row.Status;
            var canView = Allowed(PermissionNames.PracticeReservationsView);
            var canCheckIn = canActToday && !row.HasRelated && status == ReservationStatus.Active;
            var route = $"/api/v1/reception/practices/{practiceId}/reservations/{row.Id}";
            return new(row.Id, "Reservation", row.Category, label.Ar, label.En, date, occurredAt,
                row.Reference!, status.ToString(), canView ? row.PatientId : null, canView ? row.NameAr : null, canView ? row.NameEn : null,
                [new("ViewReservation", canView, canView ? route : null),
                    new("CheckIn", canCheckIn && now >= row.OccurredAtUtc.AddMinutes(-practice.CheckInOpenBeforeMinutes) && Allowed(PermissionNames.PracticeTicketsCheckIn),
                        $"/api/v1/practices/{practiceId}/reservations/{row.Id}/check-in"),
                    new("ForceCheckIn", canCheckIn && Allowed(PermissionNames.PracticeTicketsForceCheckIn),
                        $"/api/v1/practices/{practiceId}/reservations/{row.Id}/force-check-in"),
                    new("RestoreNoShow", canActToday && status == ReservationStatus.NoShow && Allowed(PermissionNames.PracticeReservationsRestoreNoShow), route + "/restore-no-show")]);
        }
        if (row.Source == WorklistSource.Ticket)
        {
            var status = (TicketStatus)row.Status;
            var canView = Allowed(PermissionNames.PracticeTicketsView);
            var route = $"/api/v1/practices/{practiceId}/tickets/{row.Id}";
            return new(row.Id, "Ticket", row.Category, label.Ar, label.En, date, occurredAt,
                row.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), status.ToString(), canView ? row.PatientId : null,
                canView ? row.NameAr : null, canView ? row.NameEn : null, [new("ViewTicket", canView, canView ? route : null),
                    new("OpenQueue", canView, $"/api/v1/practices/{practiceId}/queue"),
                    new("RestoreNoShow", canActToday && !row.HasRelated && status == TicketStatus.NoShow && Allowed(PermissionNames.PracticeTicketsRestoreNoShow), route + "/restore-no-show")]);
        }
        return new(row.Id, "Handover", row.Category, label.Ar, label.En, date, occurredAt,
            row.Id.ToString(), ((HandoverStatus)row.Status).ToString(), null, null, null,
            [new("ViewHandover", true, $"/api/v1/reception/practices/{practiceId}/handovers/{row.Id}")]);
    }

    private static bool Can(WorklistPractice practice, ReportScope scope, string permission)
        => practice.Permissions.Contains(permission) && scope.Permissions.Contains(permission);

    private sealed record WorklistPractice(bool IsActive, string TimeZoneId, int CheckInOpenBeforeMinutes, HashSet<string> Permissions);
    private enum WorklistSource { Reservation, Ticket, Handover }
    private sealed class WorklistRow
    {
        public Guid Id { get; init; }
        public Guid PracticeId { get; init; }
        public WorklistSource Source { get; init; }
        public int Status { get; init; }
        public WorklistCategory Category { get; init; }
        public DateTime OccurredAtUtc { get; init; }
        public string? Reference { get; init; }
        public int Number { get; init; }
        public Guid? PatientId { get; init; }
        public string? NameAr { get; init; }
        public string? NameEn { get; init; }
        public bool HasRelated { get; init; }
    }

    private static (string Ar, string En) Label(WorklistCategory c) => c switch
    {
        WorklistCategory.UpcomingBooking => ("حجز قادم", "Upcoming booking"), WorklistCategory.AwaitingCheckIn => ("بانتظار تسجيل الحضور", "Awaiting check-in"),
        WorklistCategory.LateArrival => ("وصول متأخر", "Late arrival"), WorklistCategory.QueueAttention => ("متابعة الطابور", "Queue attention"),
        WorklistCategory.ReservationNoShow => ("عدم حضور الحجز", "Reservation no-show"), WorklistCategory.TicketNoShow => ("عدم حضور التذكرة", "Ticket no-show"),
        _ => ("تسليم مفتوح", "Open handover")
    };
}

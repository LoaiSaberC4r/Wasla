using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Reporting;
using Wasla.Domain.Reservations;
using Wasla.Domain.Security;
using Wasla.Domain.Tickets;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed partial class ReportingQueryService
{
    private sealed record OperationalSources(IReadOnlyList<ReservationReportingFact> Reservations, IReadOnlyList<TicketReportingFact> Tickets, long ExcludedSourceCount = 0);

    private async Task<OperationalSources> OperationalSourcesAsync(ReportScope scope, ReportFilter f, ReportingWindow w,
        bool includeBreakdownReasons, CancellationToken ct, bool includeReservations = true, bool includeTickets = true)
    {
        var lower = DateOnly.FromDayNumber(Math.Max(0, w.FromDate.DayNumber - 2)).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var upper = DateOnly.FromDayNumber(Math.Min(DateOnly.MaxValue.DayNumber, w.ToDate.DayNumber + 2)).ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        var reservationScope = db.AllReservations.AsNoTracking().Where(r => scope.PracticeIds.Contains(r.DoctorPracticeId) && r.CreatedOnUtc <= w.AsOfUtc &&
            (f.SegmentId == null || r.SegmentId == f.SegmentId) && (f.VisitTypeId == null || r.VisitTypeId == f.VisitTypeId) &&
            (f.BookingSource == null || r.BookingSource == f.BookingSource) &&
            (r.CreatedOnUtc >= lower && r.CreatedOnUtc <= upper || r.BusinessDate >= w.FromDate && r.BusinessDate <= w.ToDate ||
                db.AllReservationHistories.Any(h => h.ReservationId == r.Id && (h.OccurredOnUtc <= w.AsOfUtc && (h.OccurredOnUtc >= lower && h.OccurredOnUtc <= upper ||
                    h.NewBusinessDate >= w.FromDate && h.NewBusinessDate <= w.ToDate) || h.OldBusinessDate >= w.FromDate && h.OldBusinessDate <= w.ToDate))));
        var reservations = !includeReservations ? [] : await reservationScope.Select(r => new
        {
            r.Id, r.DoctorId, r.DoctorPracticeId, r.PatientId, r.SegmentId, r.VisitTypeId, r.VisitTypeCodeSnapshot,
            r.BookingSource, r.CreatedByApplicationUserId, r.CreatedOnUtc, r.TimeZoneIdSnapshot, r.BusinessDate,
            r.ScheduledStartUtc, r.LastRescheduledOnUtc, r.ModifiedOnUtc, r.Status, r.CheckInGracePeriodMinutesSnapshot,
            r.SlotDurationMinutesSnapshot
        }).ToArrayAsync(ct);
        var ticketQuery = db.AllTickets.AsNoTracking().Where(t => scope.PracticeIds.Contains(t.DoctorPracticeId) && t.CheckInTimeUtc <= w.AsOfUtc &&
            (f.SegmentId == null || t.SegmentId == f.SegmentId) && (f.VisitTypeId == null || t.VisitTypeId == f.VisitTypeId) &&
            (f.BookingSource == null || t.ReservationId != null && db.AllReservations.Any(r => r.Id == t.ReservationId && r.BookingSource == f.BookingSource)) &&
            (t.BusinessDate >= w.FromDate && t.BusinessDate <= w.ToDate || db.AllTicketHistories.Any(h => h.TicketId == t.Id && h.OccurredOnUtc <= w.AsOfUtc && h.OccurredOnUtc >= lower && h.OccurredOnUtc <= upper) ||
                includeReservations && t.ReservationId != null && reservationScope.Any(r => r.Id == t.ReservationId.Value)));
        var ticketFacts = includeTickets ? await TicketFactsAsync(ticketQuery, w, f.TicketStatus, includeEvents: true, ct) : [];
        var reservationEvents = new List<(Guid ReservationId, ReservationReportingEvent Event)>();
        foreach (var ids in reservations.Select(r => r.Id).Chunk(500))
        {
            // Later reschedules can carry the previous slot needed to reconstruct an as-of reservation.
            var events = await db.AllReservationHistories.Where(h => ids.Contains(h.ReservationId) &&
                    (h.OccurredOnUtc <= w.AsOfUtc || h.EventType == ReservationHistoryEventType.Rescheduled))
                .Select(h => new
                {
                    h.ReservationId,
                    Event = new ReservationReportingEvent(h.EventType, h.OccurredOnUtc, h.ToStatus, h.OldBusinessDate,
                        h.OldScheduledStartUtc, h.NewBusinessDate, h.NewScheduledStartUtc, h.ActionInitiator,
                        h.PerformedByApplicationUserId, includeBreakdownReasons ? h.ReasonCode : null, null, h.Id)
                }).ToArrayAsync(ct);
            reservationEvents.AddRange(events.Select(h => (h.ReservationId, h.Event)));
        }
        var reservationHistory = reservationEvents.ToLookup(h => h.ReservationId, h => h.Event);
        var reservationFacts = reservations.Select(r =>
        {
            var allHistory = reservationHistory[r.Id].OrderBy(h => h.RecordedAtUtc).ThenBy(h => h.EventType).ToArray();
            var history = allHistory.Where(h => h.RecordedAtUtc <= w.AsOfUtc).ToArray();
            var changes = history.Where(h => h.EventType == ReservationHistoryEventType.Rescheduled).ToArray();
            var original = allHistory.FirstOrDefault(h => h.EventType == ReservationHistoryEventType.Rescheduled)?.OldStartUtc
                ?? (r.LastRescheduledOnUtc is null ? r.ScheduledStartUtc : (DateTime?)null);
            var latest = changes.LastOrDefault();
            DateTime start;
            DateOnly date;
            if (r.LastRescheduledOnUtc is null || r.LastRescheduledOnUtc <= w.AsOfUtc) { start = r.ScheduledStartUtc; date = r.BusinessDate; }
            else if (latest?.NewStartUtc is { } known && latest.NewBusinessDate is { } knownDate) { start = known; date = knownDate; }
            else
            {
                var next = allHistory.FirstOrDefault(h => h.EventType == ReservationHistoryEventType.Rescheduled && h.RecordedAtUtc > w.AsOfUtc);
                if (next?.OldStartUtc is not { } previousStart || next.OldBusinessDate is not { } previousDate)
                    return null;
                start = previousStart; date = previousDate;
            }
            ReservationStatus? state = r.ModifiedOnUtc is null || r.ModifiedOnUtc <= w.AsOfUtc ? r.Status :
                history.LastOrDefault(h => h.ToStatus != null)?.ToStatus;
            return new ReservationReportingFact(r.Id, r.DoctorId, r.DoctorPracticeId, r.PatientId, r.SegmentId, r.VisitTypeId,
                r.VisitTypeCodeSnapshot, r.BookingSource, r.CreatedByApplicationUserId, r.CreatedOnUtc,
                OperationalKpiCalculator.LocalDate(r.CreatedOnUtc, r.TimeZoneIdSnapshot), date, start, original,
                r.CheckInGracePeriodMinutesSnapshot, state, r.TimeZoneIdSnapshot,
                history, r.SlotDurationMinutesSnapshot);
        }).OfType<ReservationReportingFact>().Where(r => f.ReservationStatus == null || r.Status == f.ReservationStatus).ToArray();
        return new(reservationFacts, ticketFacts, reservations.Length - reservationFacts.Length +
            reservationFacts.LongCount(r => r.Status == null) + ticketFacts.LongCount(t => t.Status == null));
    }

    private async Task<TicketReportingFact[]> TicketFactsAsync(IQueryable<Ticket> query, ReportingWindow w,
        TicketStatus? status, bool includeEvents, CancellationToken ct)
    {
        var tickets = await query.Select(t => new
        {
            t.Id, t.DoctorId, t.DoctorPracticeId, t.PatientId, t.ReservationId, t.SegmentId, t.VisitTypeId,
            t.VisitTypeCodeSnapshot, t.SegmentPrioritySnapshot, t.Source, t.BusinessDate, t.CheckInTimeUtc,
            t.LastUpdatedOnUtc, t.Status, t.PracticeTimeZoneIdSnapshot, t.TicketNumber
        }).ToArrayAsync(ct);
        var ticketEvents = new List<(Guid TicketId, TicketReportingEvent Event)>();
        foreach (var ids in tickets.Where(t => includeEvents || t.LastUpdatedOnUtc > w.AsOfUtc).Select(t => t.Id).Chunk(500))
        {
            var events = await db.AllTicketHistories.Where(h => ids.Contains(h.TicketId) && h.OccurredOnUtc <= w.AsOfUtc)
                .Select(h => new { h.TicketId, Event = new TicketReportingEvent(h.EventType, h.OccurredOnUtc, h.ToStatus, h.ActorApplicationUserId, h.Id) })
                .ToArrayAsync(ct);
            ticketEvents.AddRange(events.Select(h => (h.TicketId, h.Event)));
        }
        var ticketHistory = ticketEvents.ToLookup(h => h.TicketId, h => h.Event);
        return tickets.Select(t => new TicketReportingFact(t.Id, t.DoctorId, t.DoctorPracticeId, t.PatientId,
            t.ReservationId, t.SegmentId, t.VisitTypeId, t.VisitTypeCodeSnapshot, t.SegmentPrioritySnapshot, t.Source,
            t.BusinessDate, t.CheckInTimeUtc, t.LastUpdatedOnUtc <= w.AsOfUtc ? t.Status :
                ticketHistory[t.Id].OrderBy(h => h.RecordedAtUtc).ThenBy(h => h.EventType).LastOrDefault(h => h.ToStatus != null)?.ToStatus,
            t.PracticeTimeZoneIdSnapshot, t.TicketNumber,
            includeEvents ? ticketHistory[t.Id].ToArray() : []))
            .Where(t => status == null || t.Status == status).ToArray();
    }
    private ReportSeriesPoint[] BuildSeries(OperationalSources source, ReportGrouping grouping, ReportingWindow w)
    {
        if (grouping is not (ReportGrouping.Day or ReportGrouping.Week or ReportGrouping.Month)) return [];
        string Key(DateOnly d) => grouping == ReportGrouping.Month ? d.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)
            : grouping == ReportGrouping.Week ? d.AddDays(-((int)d.DayOfWeek + 6) % 7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var periods = Enumerable.Range(w.FromDate.DayNumber, w.ToDate.DayNumber - w.FromDate.DayNumber + 1)
            .Select(DateOnly.FromDayNumber).GroupBy(Key)
            .Select(g => (Key: g.Key, FromDate: g.First(), ToDate: g.Last())).ToArray();
        // These six series use creation, scheduled, attendance and completion-event dates independently.
        // Keep entire facts (including earlier lifecycle events) in every relevant period.
        var reservations = source.Reservations.SelectMany(r => new[] { r.CreatedBusinessDate, r.ScheduledBusinessDate }
            .Where(d => OperationalKpiCalculator.InWindow(d, w)).Select(Key).Distinct().Select(key => (Key: key, Fact: r)))
            .ToLookup(x => x.Key, x => x.Fact);
        var tickets = source.Tickets.SelectMany(t => new[] { t.BusinessDate }.Concat(t.Events
                .Where(e => e.EventType == TicketHistoryEventType.Completed)
                .Select(e => OperationalKpiCalculator.LocalDate(e.RecordedAtUtc, t.TimeZoneId)))
            .Where(d => OperationalKpiCalculator.InWindow(d, w)).Select(Key).Distinct().Select(key => (Key: key, Fact: t)))
            .ToLookup(x => x.Key, x => x.Fact);
        return periods.Select(period =>
        {
            var window = w with { FromDate = period.FromDate, ToDate = period.ToDate };
            return new ReportSeriesPoint(period.Key, period.Key, period.Key, calculator.Calculate(reservations[period.Key].ToArray(), tickets[period.Key].ToArray(), window)
                .Where(m => m.MetricCode is "BookingsCreated" or "AppointmentsScheduled" or "CheckIns" or "TicketsCompleted" or "WalkInShare" or "WaitToFirstCall").ToArray());
        }).ToArray();
    }
    private async Task<Func<IReadOnlyList<ReportSeriesPoint>>> LoadBreakdownsAsync(ReportScope scope, OperationalSources source, ReportingWindow w,
        ReportGrouping grouping, FinancialSources? finance, IReadOnlyList<Guid>? financialPracticeIds, bool financialOnly, string code,
        Wasla.Domain.Reporting.PracticeReportingPolicySnapshot[] policies, ReportFilter filter, bool export, CancellationToken ct)
    {
        var names = await db.DoctorPractices.AsNoTracking().Where(p => scope.PracticeIds.Contains(p.Id))
            .Select(p => new { p.Id, p.NameAr, p.NameEn }).ToArrayAsync(ct);
        var patientMetrics = scope.Actor == ReportActor.Doctor && code == "practice-comparison" ? await PracticePatientMetricsAsync(scope, source, w, export, ct) : null;
        var hasDimension = !financialOnly && grouping is ReportGrouping.Segment or ReportGrouping.VisitType;
        var keys = !hasDimension ? [] : grouping == ReportGrouping.Segment ? source.Reservations.Select(r => r.SegmentId).Concat(source.Tickets.Select(t => t.SegmentId)).Distinct().ToArray()
            : source.Reservations.Select(r => r.VisitTypeId).Concat(source.Tickets.Select(t => t.VisitTypeId)).Distinct().ToArray();
        var labels = !hasDimension ? [] : grouping == ReportGrouping.Segment
            ? await db.DoctorPracticeSegments.AsNoTracking().Where(s => keys.Contains(s.Id)).Select(s => new { s.Id, s.NameAr, s.NameEn }).ToArrayAsync(ct)
            : await db.DoctorPracticeVisitTypes.AsNoTracking().Where(t => keys.Contains(t.Id)).Select(t => new { t.Id, t.NameAr, t.NameEn }).ToArrayAsync(ct);
        var needsBookingBreakdown = !financialOnly && code is "reservations" or "overview";
        var receptionActors = !needsBookingBreakdown ? [] : await db.Receptions.AsNoTracking().Where(r => r.OwnerDoctorId == scope.DoctorId).Select(r => r.ApplicationUserId).ToArrayAsync(ct);
        var doctorActor = !needsBookingBreakdown ? null : await db.Doctors.AsNoTracking().Where(d => d.Id == scope.DoctorId).Select(d => (Guid?)d.ApplicationUserId).SingleOrDefaultAsync(ct);
        return () =>
        {
            var reservationGroups = source.Reservations.ToLookup(r => r.PracticeId);
            var ticketGroups = source.Tickets.ToLookup(t => t.PracticeId);
            var result = names.Select(p =>
            {
                var practiceSource = new OperationalSources(reservationGroups[p.Id].ToArray(), ticketGroups[p.Id].ToArray());
                var operations = financialOnly ? [] : calculator.Calculate(practiceSource.Reservations, practiceSource.Tickets, w);
                var capacity = financialOnly ? null : CapacityMetrics(policies, scope with { PracticeIds = [p.Id] }, practiceSource, w, filter)
                    .ToDictionary(m => m.MetricCode);
                return new ReportSeriesPoint(p.Id.ToString(), p.NameAr, p.NameEn,
                    operations.Select(m => capacity?.GetValueOrDefault(m.MetricCode) ?? m)
                        .Concat(patientMetrics?.GetValueOrDefault(p.Id) ?? [])
                        .Concat(finance is null || financialPracticeIds?.Contains(p.Id) != true ? []
                            : FinancialMetrics(FinancialPractice(finance, p.Id), w, financialOnly ? code : "operating-finance")).ToArray());
            }).ToList();
            if (hasDimension)
            {
                result = labels.Select(l => new ReportSeriesPoint(l.Id.ToString(), l.NameAr, l.NameEn, calculator.Calculate(
                    source.Reservations.Where(r => (grouping == ReportGrouping.Segment ? r.SegmentId : r.VisitTypeId) == l.Id).ToArray(),
                    source.Tickets.Where(t => (grouping == ReportGrouping.Segment ? t.SegmentId : t.VisitTypeId) == l.Id).ToArray(), w))).ToList();
            }
            if (!financialOnly && grouping == ReportGrouping.Source)
                result = Enum.GetValues<ReservationBookingSource>().Select(s => new ReportSeriesPoint("source:" + s, s switch
                { ReservationBookingSource.Patient => "المريض", ReservationBookingSource.FamilyMember => "أحد أفراد الأسرة", _ => "الاستقبال" }, s.ToString(),
                    calculator.Calculate(source.Reservations.Where(r => r.BookingSource == s).ToArray(), source.Tickets.Where(t =>
                        source.Reservations.Any(r => r.Id == t.ReservationId && r.BookingSource == s)).ToArray(), w))).ToList();
            if (!financialOnly && grouping == ReportGrouping.Status)
                result = source.Reservations.Where(r => OperationalKpiCalculator.InWindow(r.ScheduledBusinessDate, w)).GroupBy(r => r.Status)
                    .Select(g => new ReportSeriesPoint("reservation-status:" + (g.Key?.ToString() ?? "Unknown"), g.Key?.ToString() ?? "غير معلوم", g.Key?.ToString() ?? "Unknown",
                        [calculator.Count("ReservationStatusDistribution", g.Count())])).ToList();
            if (needsBookingBreakdown)
            {
                foreach (var day in source.Reservations.Where(r => OperationalKpiCalculator.InWindow(r.CreatedBusinessDate, w)).GroupBy(r => r.CreatedBusinessDate.DayOfWeek).OrderBy(g => g.Key))
                    result.Add(new("BookingWeekday:" + day.Key, "يوم إنشاء الحجز: " + day.Key, "Booking creation weekday: " + day.Key, [calculator.Count("BookingsCreated", day.Count(), day.Count())]));
                foreach (var hour in source.Reservations.Where(r => OperationalKpiCalculator.InWindow(r.CreatedBusinessDate, w))
                    .GroupBy(r => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.CreatedAtUtc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(r.TimeZoneId)).Hour).OrderBy(g => g.Key))
                    result.Add(new("BookingHour:" + hour.Key, $"ساعة إنشاء الحجز {hour.Key:00}:00", $"Booking creation hour {hour.Key:00}:00", [calculator.Count("BookingsCreated", hour.Count(), hour.Count())]));
                foreach (var reason in source.Reservations.SelectMany(r => r.Events.Where(e => e.EventType == ReservationHistoryEventType.Cancelled &&
                    OperationalKpiCalculator.InWindow(OperationalKpiCalculator.LocalDate(e.RecordedAtUtc, r.TimeZoneId), w))).GroupBy(e => e.ReasonCode ?? "NotRecorded"))
                    result.Add(new("CancellationReason:" + reason.Key, "سبب الإلغاء: " + reason.Key, "Cancellation reason: " + reason.Key, [calculator.Count("CancellationsByEvent", reason.Count(), reason.Count())]));
                foreach (var initiator in source.Reservations.SelectMany(r => r.Events.Where(e => e.EventType == ReservationHistoryEventType.Cancelled &&
                    OperationalKpiCalculator.InWindow(OperationalKpiCalculator.LocalDate(e.RecordedAtUtc, r.TimeZoneId), w))).GroupBy(e => e.Initiator))
                    result.Add(new("CancellationInitiator:" + initiator.Key, "منفذ الإلغاء: " + initiator.Key, "Cancellation initiator: " + initiator.Key, [calculator.Count("CancellationsByEvent", initiator.Count(), initiator.Count())]));
                foreach (var creator in source.Reservations.Where(r => OperationalKpiCalculator.InWindow(r.CreatedBusinessDate, w))
                    .GroupBy(r => r.CreatedBy == doctorActor ? "Doctor" : receptionActors.Contains(r.CreatedBy) ? "Reception" : "OtherRecordedActor"))
                    result.Add(new("BookingCreator:" + creator.Key, "منشئ الحجز: " + creator.Key, "Booking creator: " + creator.Key, [calculator.Count("BookingsCreated", creator.Count(), creator.Count())]));
                var created = source.Reservations.Where(r => OperationalKpiCalculator.InWindow(r.CreatedBusinessDate, w)).ToArray();
                var ids = created.Select(r => r.Id).ToHashSet();
                var cohortTickets = source.Tickets.Where(t => t.ReservationId is { } id && ids.Contains(id)).ToArray();
                result.Add(new("BookingCreationCohortFunnel", "مسار دفعة إنشاء الحجز كما في تاريخ التقرير", "Booking creation cohort funnel at AsOfUtc",
                    [calculator.Count("BookingsCreated", created.Length), calculator.Count("CheckIns", cohortTickets.Select(t => t.ReservationId).Distinct().Count()),
                        calculator.Count("TicketsCompleted", cohortTickets.Count(t => t.Status == TicketStatus.Completed))]));
            }
            if (!financialOnly && code is "queue" or "overview" or "activity")
            {
                foreach (var priority in source.Tickets.GroupBy(t => t.Priority))
                    result.Add(new("SegmentPriority:" + priority.Key, "أولوية الشريحة: " + priority.Key, "Segment priority: " + priority.Key,
                        calculator.Calculate([], priority.ToArray(), w).Where(m => m.MetricCode is "CheckIns" or "WaitToFirstCall" or "WaitToServiceStart" or "ServiceDuration").ToArray()));
                foreach (var age in source.Tickets.Where(t => t.Status == TicketStatus.Waiting && OperationalKpiCalculator.InWindow(t.BusinessDate, w))
                    .GroupBy(t => (w.AsOfUtc - t.CheckInAtUtc).TotalMinutes < 15 ? "0-15" : (w.AsOfUtc - t.CheckInAtUtc).TotalMinutes < 30 ? "15-30" : (w.AsOfUtc - t.CheckInAtUtc).TotalMinutes < 60 ? "30-60" : "60+"))
                    result.Add(new("WaitingAgeMinutes:" + age.Key, "عمر الانتظار بالدقائق " + age.Key, "Waiting age in minutes " + age.Key, [calculator.Count("Waiting", age.Count(), age.Count())]));
            }
            return result;
        };
    }
    private IQueryable<Ticket> ReportDetailTickets(ReportScope scope, ReportFilter filter, ReportingWindow window) =>
        db.AllTickets.AsNoTracking().Where(t => scope.PracticeIds.Contains(t.DoctorPracticeId) &&
            t.CheckInTimeUtc <= window.AsOfUtc && t.BusinessDate >= window.FromDate && t.BusinessDate <= window.ToDate &&
            (filter.SegmentId == null || t.SegmentId == filter.SegmentId) &&
            (filter.VisitTypeId == null || t.VisitTypeId == filter.VisitTypeId) &&
            (filter.BookingSource == null || t.ReservationId != null &&
                db.AllReservations.Any(r => r.Id == t.ReservationId && r.BookingSource == filter.BookingSource)));

    private static IQueryable<Ticket> ReportTicketPage(IQueryable<Ticket> tickets, ReportFilter filter)
    {
        var ordered = filter.SortBy == "Amount" ? tickets.OrderBy(t => t.Id.ToString()) :
            (filter.SortDirection == "asc" ? tickets.OrderBy(t => t.BusinessDate) : tickets.OrderByDescending(t => t.BusinessDate))
                .ThenBy(t => t.Id.ToString());
        return ordered.Skip((filter.PageNumber - 1) * filter.PageSize).Take(filter.PageSize);
    }

    private static int OperationalDetailCount(string code, OperationalSources source, ReportingWindow w) =>
        (code is "queue" or "patients" ? 0 : source.Reservations.Count(r =>
            OperationalKpiCalculator.InWindow(r.ScheduledBusinessDate, w) || OperationalKpiCalculator.InWindow(r.CreatedBusinessDate, w))) +
        (code == "reservations" ? 0 : source.Tickets.Count(t => OperationalKpiCalculator.InWindow(t.BusinessDate, w)));

    private async Task<(IReadOnlyList<ReportRecord> Items, int Total)> OperationalDetailsAsync(
        ReportScope scope, string code, OperationalSources source, ReportFilter f, ReportingWindow w, int? exportLimit, CancellationToken ct)
    {
        var reservations = code is "queue" or "patients" ? [] : source.Reservations
            .Where(r => OperationalKpiCalculator.InWindow(r.ScheduledBusinessDate, w) || OperationalKpiCalculator.InWindow(r.CreatedBusinessDate, w))
            .ToArray();
        var tickets = code == "reservations" ? [] : source.Tickets
            .Where(t => OperationalKpiCalculator.InWindow(t.BusinessDate, w)).ToArray();
        var count = reservations.Length + tickets.Length;
        if (count == 0 || exportLimit.HasValue && count > exportLimit.Value) return ([], count);

        var candidates = reservations.Select(r => new OperationalDetail(r.Id, r.ScheduledBusinessDate,
                r.Id.ToString(), r.Status?.ToString() ?? "Unknown", r, null))
            .Concat(tickets.Select(t => new OperationalDetail(t.Id, t.BusinessDate,
                t.TicketNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), t.Status?.ToString() ?? "Unknown", null, t)));
        var ascending = f.SortDirection == "asc";
        var sorted = f.SortBy switch
        {
            "Status" => (ascending ? candidates.OrderBy(r => r.Status) : candidates.OrderByDescending(r => r.Status)).ThenBy(r => r.Id),
            "Reference" => (ascending ? candidates.OrderBy(r => r.Reference) : candidates.OrderByDescending(r => r.Reference)).ThenBy(r => r.Id),
            "Amount" => candidates.OrderBy(r => r.Id),
            _ => (ascending ? candidates.OrderBy(r => r.BusinessDate) : candidates.OrderByDescending(r => r.BusinessDate)).ThenBy(r => r.Id)
        };
        IEnumerable<OperationalDetail> page;
        if (exportLimit is null && code is ("queue" or "patients") && f.TicketStatus is null &&
            f.SortBy is ("Date" or "Amount") && db.Database.IsSqlServer())
        {
            // Ticket business dates, identifiers, and dimensional snapshots are immutable.
            // Reconstructed status is still taken from the captured facts for the selected page.
            var ids = await ReportTicketPage(ReportDetailTickets(scope, f, w), f).Select(t => t.Id).ToArrayAsync(ct);
            var selected = ids.ToHashSet();
            var byId = candidates.Where(candidate => selected.Contains(candidate.Id)).ToDictionary(candidate => candidate.Id);
            page = ids.Select(id => byId[id]);
        }
        else page = exportLimit.HasValue ? sorted : sorted.Skip((f.PageNumber - 1) * f.PageSize).Take(f.PageSize);
        var selectedRows = page.ToArray();
        var access = await OperationalDetailAccessAsync(scope, selectedRows.Any(r => r.Reservation is not null),
            selectedRows.Any(r => r.Ticket is not null), ct);
        return (selectedRows.Select(row => row.Reservation is { } reservation ? access.Reservation(reservation) : access.Ticket(row.Ticket!)).ToArray(), count);
    }

    private async Task<OperationalDetailAccess> OperationalDetailAccessAsync(ReportScope scope, bool reservations, bool tickets, CancellationToken ct) =>
        new(scope.Actor,
            scope.Permissions.Contains(PermissionNames.DoctorPracticeReservationsViewOwn),
            scope.Permissions.Contains(PermissionNames.DoctorPracticeTicketsViewOwn),
            scope.Actor == ReportActor.Reception && reservations ? await DelegatedPracticesAsync(scope, PermissionNames.PracticeReservationsView, ct) : [],
            scope.Actor == ReportActor.Reception && tickets ? await DelegatedPracticesAsync(scope, PermissionNames.PracticeTicketsView, ct) : []);

    private sealed record OperationalDetailAccess(ReportActor Actor, bool DoctorReservationView, bool DoctorTicketView,
        Guid[] ReceptionReservations, Guid[] ReceptionTickets)
    {
        public ReportRecord Reservation(ReservationReportingFact r)
        {
            var allowed = DoctorReservationView && Actor == ReportActor.Doctor || ReceptionReservations.Contains(r.PracticeId);
            var route = Actor == ReportActor.Doctor ? $"/api/v1/doctors/me/practices/{r.PracticeId}/reservations/{r.Id}"
                : $"/api/v1/reception/practices/{r.PracticeId}/reservations/{r.Id}";
            return new(r.Id, "Reservation", r.PracticeId, r.ScheduledBusinessDate, DateTime.SpecifyKind(r.CreatedAtUtc, DateTimeKind.Utc),
                r.Id.ToString(), r.Status?.ToString() ?? "Unknown", allowed ? r.PatientId : null, DetailRoute: allowed ? route : null,
                AvailableActions: [new("ViewDetails", allowed, allowed ? route : null, allowed ? null : "Report.UnderlyingPermissionRequired")]);
        }

        public ReportRecord Ticket(TicketReportingFact t)
        {
            var allowed = DoctorTicketView && Actor == ReportActor.Doctor || ReceptionTickets.Contains(t.PracticeId);
            var route = $"/api/v1/practices/{t.PracticeId}/tickets/{t.Id}";
            return new(t.Id, "Ticket", t.PracticeId, t.BusinessDate, DateTime.SpecifyKind(t.CheckInAtUtc, DateTimeKind.Utc),
                t.TicketNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), t.Status?.ToString() ?? "Unknown",
                allowed ? t.PatientId : null, DetailRoute: allowed ? route : null,
                AvailableActions: [new("ViewDetails", allowed, allowed ? route : null)]);
        }
    }

    private readonly record struct OperationalDetail(Guid Id, DateOnly BusinessDate, string Reference, string Status,
        ReservationReportingFact? Reservation, TicketReportingFact? Ticket);

    private Task<Guid[]> DelegatedPracticesAsync(ReportScope s, string permission, CancellationToken ct)
    {
        if (!s.Permissions.Contains(permission)) return Task.FromResult<Guid[]>([]);
        var id = SystemPermissionIds.For(permission);
        return (from a in db.ReceptionPracticeAssignments.AsNoTracking()
            join p in db.ReceptionPracticeAssignmentPermissions.AsNoTracking() on a.Id equals p.AssignmentId
            join r in db.Receptions.AsNoTracking() on a.ReceptionId equals r.Id
            where r.ApplicationUserId == s.ActorId && a.IsActive && p.PermissionId == id && s.PracticeIds.Contains(a.DoctorPracticeId)
            select a.DoctorPracticeId).Distinct().ToArrayAsync(ct);
    }
}

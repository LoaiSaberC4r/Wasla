using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Reporting;
using Wasla.Domain.Practices;
using Wasla.Domain.Reporting;
using Wasla.Domain.Reservations;
using Wasla.Domain.Tickets;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed partial class ReportingQueryService
{
    private ReportMetric[] CapacityMetrics(PracticeReportingPolicySnapshot[] snapshots, ReportScope scope, OperationalSources source,
        ReportingWindow w, ReportFilter filter)
    {
        decimal availableMinutes = 0, bookedMinutes = 0, serviceMinutes = 0;
        decimal quota = 0, consumed = 0;
        decimal patientLimit = 0; var patientLimitMissing = false;
        var missing = 0; var days = 0; var forecast = false; var quotaMissing = false;
        var snapshotsByPractice = snapshots.ToLookup(s => s.PracticeId);
        var bookedByDay = source.Reservations.Where(r => r.DurationMinutes > 0 &&
                !r.Events.Any(e => e.EventType == ReservationHistoryEventType.Cancelled && e.RecordedAtUtc < r.ScheduledStartUtc))
            .ToLookup(r => (r.PracticeId, r.ScheduledBusinessDate));
        var reservedQuota = source.Reservations.Where(r => r.Status is ReservationStatus.Active or ReservationStatus.ConvertedToTicket or ReservationStatus.NoShow)
            .ToLookup(r => (r.PracticeId, r.SegmentId, r.ScheduledBusinessDate));
        var walkInQuota = source.Tickets.Where(t => t.Source == TicketSource.WalkIn)
            .ToLookup(t => (t.PracticeId, t.SegmentId, t.BusinessDate));
        var ticketsByPractice = source.Tickets.ToLookup(t => t.PracticeId);
        foreach (var practiceId in scope.PracticeIds)
        {
            List<(DateTime Start, DateTime End)> available = [], booked = [];
            var history = snapshotsByPractice[practiceId].GroupBy(s => s.RecordedAtUtc)
                .Select(g => g.MaxBy(s => s.RevisionNumber)!).OrderBy(s => s.RecordedAtUtc).ToArray();
            if (history.Length == 0) { missing += w.ToDate.DayNumber - w.FromDate.DayNumber + 1; days += w.ToDate.DayNumber - w.FromDate.DayNumber + 1; continue; }
            var policies = history.Select(s => JsonSerializer.Deserialize<PracticeReportingPolicy>(s.PolicyJson)
                ?? throw new InvalidOperationException("Reporting policy snapshot is invalid.")).ToArray();
            var latest = policies[^1]; var today = OperationalKpiCalculator.LocalDate(w.AsOfUtc, latest.TimeZoneId);
            var latestZone = TimeZoneInfo.FindSystemTimeZoneById(latest.TimeZoneId);
            var schedules = new Dictionary<PracticeReportingPolicy, CapacitySchedule>();
            var serviceIntervals = new List<(DateTime Start, DateTime End)>();
            foreach (var ticket in ticketsByPractice[practiceId])
            {
                var starts = ticket.Events.Where(e => e.EventType == TicketHistoryEventType.InProgress)
                    .Select(e => e.RecordedAtUtc).Order().ToArray();
                if (starts.Length == 0) continue;
                foreach (var completed in ticket.Events.Where(e => e.EventType == TicketHistoryEventType.Completed))
                {
                    var startIndex = Array.BinarySearch(starts, completed.RecordedAtUtc);
                    // An exact match gives a zero-length interval, just as the original event selection did.
                    if (startIndex < -1)
                        serviceIntervals.Add((starts[~startIndex - 1], completed.RecordedAtUtc));
                }
            }
            var dayPolicyIndex = 0;
            for (var dayNumber = w.FromDate.DayNumber; dayNumber <= w.ToDate.DayNumber; ++dayNumber)
            {
                var date = DateOnly.FromDayNumber(dayNumber); ++days;
                var sections = new List<(PracticeReportingPolicy Policy, DateTime From, DateTime Before)>();
                if (date >= today) { sections.Add((latest, DateTime.MinValue, DateTime.MaxValue)); forecast = true; }
                else
                {
                    var boundary = ReportingTimeScope.DateBoundaryUtc(date, latestZone);
                    if (history[0].RecordedAtUtc > boundary) { ++missing; continue; }
                    for (var i = 0; i < history.Length; ++i)
                        sections.Add((policies[i], history[i].RecordedAtUtc, i + 1 < history.Length ? history[i + 1].RecordedAtUtc : w.AsOfUtc));
                }
                var workingByPolicy = new Dictionary<PracticeReportingPolicy, IReadOnlyList<PracticeWorkingPeriod>>();
                IReadOnlyList<PracticeWorkingPeriod> WorkingPeriods(PracticeReportingPolicy policy)
                {
                    if (!schedules.TryGetValue(policy, out var schedule))
                    {
                        var periods = policy.Periods.Select(p => DoctorPracticeSchedulePeriod.Create(p.Id, policy.PracticeId,
                            p.DayOfWeek, p.StartTime, p.EndTime, p.SlotDurationMinutes, policy.OwnerUserId).Value).ToLookup(p => p.DayOfWeek);
                        var exceptions = policy.Exceptions.Select(e => DoctorPracticeScheduleException.Create(e.Id, policy.PracticeId,
                            e.Date, e.Type, e.StartTime, e.EndTime, e.SlotDurationMinutes, policy.OwnerUserId).Value).ToLookup(e => e.Date);
                        schedule = new(periods, exceptions, TimeZoneInfo.FindSystemTimeZoneById(policy.TimeZoneId));
                        schedules.Add(policy, schedule);
                    }
                    if (!workingByPolicy.TryGetValue(policy, out var working))
                    {
                        working = DoctorPracticeAvailabilityCalculator.GetEffectiveWorkingPeriods(date,
                            schedule.Periods[date.DayOfWeek], schedule.Exceptions[date]);
                        workingByPolicy.Add(policy, working);
                    }
                    return working;
                }
                foreach (var section in sections.Where(s => s.Policy.IsActive))
                {
                    var policy = section.Policy;
                    var working = WorkingPeriods(policy);
                    var zone = schedules[policy].Zone;
                    foreach (var period in working)
                    {
                        var localStart = date.ToDateTime(period.StartTime); var localEnd = date.ToDateTime(period.EndTime);
                        if (zone.IsInvalidTime(localStart) || zone.IsInvalidTime(localEnd)) { ++missing; continue; }
                        var start = TimeZoneInfo.ConvertTimeToUtc(localStart, zone); var end = TimeZoneInfo.ConvertTimeToUtc(localEnd, zone);
                        start = start < section.From ? section.From : start; end = end > section.Before ? section.Before : end;
                        if (end <= start) continue;
                        available.Add((start, end));
                        foreach (var reservation in bookedByDay[(practiceId, date)])
                            AddIntersection(booked, reservation.ScheduledStartUtc, reservation.ScheduledStartUtc.AddMinutes(reservation.DurationMinutes), start, end);
                    }
                }
                // Quota is a daily policy. Intraday quota changes have no trustworthy consumption
                // snapshot and remain explicitly unmeasured rather than being inferred.
                var dayPolicy = latest;
                if (date < today)
                {
                    var dayStart = ReportingTimeScope.DateBoundaryUtc(date, latestZone);
                    var dayEnd = ReportingTimeScope.DateBoundaryUtc(date.AddDays(1), latestZone);
                    while (dayPolicyIndex + 1 < history.Length && history[dayPolicyIndex + 1].RecordedAtUtc <= dayStart)
                        dayPolicyIndex++;
                    dayPolicy = policies[dayPolicyIndex];
                    if (dayPolicyIndex + 1 < history.Length && history[dayPolicyIndex + 1].RecordedAtUtc < dayEnd)
                        quotaMissing = true;
                }
                if (dayPolicy.IsActive && WorkingPeriods(dayPolicy).Count > 0)
                {
                    if (dayPolicy.MaximumDailyPatients is { } limit) patientLimit += limit;
                    else patientLimitMissing = true;
                }
                if (dayPolicy.IsActive)
                foreach (var segment in dayPolicy.Segments.Where(s => s.IsActive && s.ReservedDailyQuota != null &&
                    (filter.SegmentId == null || s.Id == filter.SegmentId)))
                {
                    quota += segment.ReservedDailyQuota!.Value;
                    consumed += reservedQuota[(practiceId, segment.Id, date)].Count();
                    consumed += walkInQuota[(practiceId, segment.Id, date)].Count();
                }
            }
            availableMinutes += ReportingTimeScope.UnionMinutes(available);
            bookedMinutes += ReportingTimeScope.UnionMinutes(booked);
            serviceMinutes += ServiceMinutes(available, serviceIntervals);
        }
        if (missing > 0) return new[] { calculator.Missing("CapacityMinutes", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"),
            calculator.Missing("UnusedCapacityMinutes", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"),
            calculator.Missing("MaximumDailyPatientCapacity", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"),
            calculator.Missing("BookedUtilization", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"),
            calculator.Missing("ActualServiceUtilization", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"),
            calculator.Missing("SegmentQuotaUtilization", ReportDataStatus.NotMeasured, "Report.HistoricalQuotaNotRecorded") }
            .Select(m => m with { ExcludedSampleCount = missing, EligibleSampleCount = Math.Max(0, days - missing) }).ToArray();
        var result = new[] { calculator.Count("CapacityMinutes", availableMinutes, days),
            calculator.Count("UnusedCapacityMinutes", Math.Max(0, availableMinutes - bookedMinutes), days),
            patientLimitMissing || quotaMissing ? calculator.Missing("MaximumDailyPatientCapacity", ReportDataStatus.NotMeasured, "Report.DailyPatientLimitNotMeasured")
                : calculator.Count("MaximumDailyPatientCapacity", patientLimit, days),
            calculator.Ratio("BookedUtilization", bookedMinutes, availableMinutes),
            calculator.Ratio("ActualServiceUtilization", serviceMinutes, availableMinutes),
            quotaMissing ? calculator.Missing("SegmentQuotaUtilization", ReportDataStatus.NotMeasured, "Report.IntradayQuotaConsumptionNotRecorded")
                : calculator.Ratio("SegmentQuotaUtilization", consumed, quota) };
        return result.Select(m => m with { EligibleSampleCount = days, WarningCode = forecast && m.Value != null ? "Report.CurrentCapacityForecastAsOfSnapshot" : m.WarningCode }).ToArray();
    }
    private sealed record CapacitySchedule(
        ILookup<DayOfWeek, DoctorPracticeSchedulePeriod> Periods,
        ILookup<DateOnly, DoctorPracticeScheduleException> Exceptions,
        TimeZoneInfo Zone);

    private static decimal ServiceMinutes(List<(DateTime Start, DateTime End)> available,
        List<(DateTime Start, DateTime End)> services)
    {
        var windows = available.OrderBy(i => i.Start).ToArray();
        var visits = services.OrderBy(i => i.Start).ToArray();
        var intersections = new List<(DateTime Start, DateTime End)>();
        var windowIndex = 0;
        var visitIndex = 0;
        while (windowIndex < windows.Length && visitIndex < visits.Length)
        {
            var window = windows[windowIndex];
            var visit = visits[visitIndex];
            AddIntersection(intersections, visit.Start, visit.End, window.Start, window.End);
            // Later intervals start no earlier, so this pair covers every overlap for the earlier end.
            if (window.End <= visit.End) windowIndex++;
            else visitIndex++;
        }
        return ReportingTimeScope.UnionMinutes(intersections);
    }

    private static void AddIntersection(List<(DateTime Start, DateTime End)> target, DateTime start, DateTime end, DateTime availableStart, DateTime availableEnd)
    {
        var left = start < availableStart ? availableStart : start;
        var right = end > availableEnd ? availableEnd : end;
        if (right > left) target.Add((left, right));
    }
}

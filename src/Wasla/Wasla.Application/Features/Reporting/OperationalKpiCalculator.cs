using Wasla.Domain.Reservations;
using Wasla.Domain.Tickets;

namespace Wasla.Application.Features.Reporting;

public sealed record ReservationReportingEvent(ReservationHistoryEventType EventType, DateTime RecordedAtUtc,
    ReservationStatus? ToStatus, DateOnly? OldBusinessDate, DateTime? OldStartUtc, DateOnly? NewBusinessDate,
    DateTime? NewStartUtc, ReservationActionInitiator Initiator, Guid? ActorId, string? ReasonCode, string? Reason, Guid Id = default);
public sealed record ReservationReportingFact(Guid Id, Guid DoctorId, Guid PracticeId, Guid PatientId,
    Guid SegmentId, Guid VisitTypeId, string VisitTypeCode, ReservationBookingSource BookingSource,
    Guid CreatedBy, DateTime CreatedAtUtc, DateOnly CreatedBusinessDate, DateOnly ScheduledBusinessDate,
    DateTime ScheduledStartUtc, DateTime? OriginalStartUtc, int? GraceMinutes, ReservationStatus? Status,
    string TimeZoneId, IReadOnlyList<ReservationReportingEvent> Events, int DurationMinutes = 0);
public sealed record TicketReportingEvent(TicketHistoryEventType EventType, DateTime RecordedAtUtc, TicketStatus? ToStatus, Guid? ActorId, Guid Id = default);
public sealed record TicketReportingFact(Guid Id, Guid DoctorId, Guid PracticeId, Guid PatientId,
    Guid? ReservationId, Guid SegmentId, Guid VisitTypeId, string VisitTypeCode, int Priority,
    TicketSource Source, DateOnly BusinessDate, DateTime CheckInAtUtc, TicketStatus? Status,
    string TimeZoneId, int TicketNumber, IReadOnlyList<TicketReportingEvent> Events);

public sealed class OperationalKpiCalculator(IKpiDefinitionRegistry registry)
{
    public ReportMetric Count(string code, decimal value, long sample = 0, ReportDataStatus status = ReportDataStatus.Complete,
        long excluded = 0, string? warning = null)
    {
        var d = registry.FindDefinition(code);
        return new(code, d.NameAr, d.NameEn, value == 0 && excluded > 0 ? null : value, d.Unit, value, null, sample, excluded,
            excluded > 0 ? ReportDataStatus.Partial : status, warning ?? (excluded > 0 ? "Report.ExcludedInvalidSamples" : null));
    }
    public ReportMetric Missing(string code, ReportDataStatus status, string warning)
    { var d = registry.FindDefinition(code); return new(code, d.NameAr, d.NameEn, null, d.Unit, null, null, 0, 0, status, warning); }

    public ReportMetric CheckIns(long count) => Count("CheckIns", count, count);
    public ReportMetric Ratio(string code, decimal numerator, decimal denominator, long excluded = 0,
        ReportDataStatus status = ReportDataStatus.Complete)
    {
        var d = registry.FindDefinition(code);
        return new(code, d.NameAr, d.NameEn, denominator > 0 ? numerator / denominator * (d.Unit == "percent" ? 100 : 1) : null,
            d.Unit, numerator, denominator, (long)denominator, excluded,
            denominator > 0 ? excluded > 0 ? ReportDataStatus.Partial : status : ReportDataStatus.NotAvailable,
            denominator == 0 ? "Report.EmptyDenominator" : excluded > 0 ? "Report.ExcludedInvalidSamples" : null);
    }

    public IReadOnlyList<ReportMetric> Calculate(IReadOnlyList<ReservationReportingFact> reservations,
        IReadOnlyList<TicketReportingFact> tickets, ReportingWindow w, string? selectedMetric = null)
    {
        bool Needs(params string[] codes) => selectedMetric is null || codes.Contains(selectedMetric, StringComparer.Ordinal);
        var scheduled = reservations.Where(r => InWindow(r.ScheduledBusinessDate, w)).ToArray();
        var booked = reservations.Where(r => InWindow(r.CreatedBusinessDate, w)).ToArray();
        var attended = tickets.Where(t => InWindow(t.BusinessDate, w)).ToArray();
        var reservationEvents = Needs("CancellationsByEvent") ? reservations.SelectMany(r => r.Events.Where(e => InWindow(LocalDate(e.RecordedAtUtc, r.TimeZoneId), w))).ToArray() : [];
        var ticketEvents = Needs("TicketsCompleted", "ServiceDuration", "CallAttempts", "Recalls", "OperationalExceptions") ? tickets.SelectMany(t => t.Events.Where(e => InWindow(LocalDate(e.RecordedAtUtc, t.TimeZoneId), w))).ToArray() : [];
        var cancellation = reservationEvents.Where(e => e.EventType == ReservationHistoryEventType.Cancelled).ToArray();
        var reschedules = Needs("RescheduleEvents", "RescheduledReservations") ? reservations.SelectMany(r => r.Events.Where(e => e.EventType == ReservationHistoryEventType.Rescheduled &&
            InWindow(LocalDate(e.RecordedAtUtc, r.TimeZoneId), w)).Select(e => (r.Id, Event: e))).ToArray() : [];
        bool CancelledBeforeSlot(ReservationReportingFact r) => r.Events.Any(e => e.EventType == ReservationHistoryEventType.Cancelled && e.RecordedAtUtc < r.ScheduledStartUtc);
        var matured = Needs("ReservationNoShowRate", "ReservationToTicketConversion") ? scheduled.Where(r => r.Status != null && r.ScheduledStartUtc <= w.AsOfUtc && !CancelledBeforeSlot(r)).ToArray() : [];
        var graceKnown = matured.Where(r => r.GraceMinutes != null && r.ScheduledStartUtc.AddMinutes(r.GraceMinutes.Value) <= w.AsOfUtc).ToArray();
        var ticketIds = Needs("ReservationToTicketConversion") ? tickets.Where(t => t.ReservationId != null && t.CheckInAtUtc <= w.AsOfUtc).Select(t => t.ReservationId!.Value).ToHashSet() : [];
        var leads = Needs("BookingLeadTimeMinutes") ? booked.Where(r => r.OriginalStartUtc >= r.CreatedAtUtc).Select(r => (decimal)(r.OriginalStartUtc!.Value - r.CreatedAtUtc).TotalMinutes).ToArray() : [];
        List<decimal> punctual = [];
        foreach (var t in Needs("PunctualArrival") ? attended.Where(t => t.ReservationId != null) : [])
        {
            var r = reservations.SingleOrDefault(r => r.Id == t.ReservationId);
            if (r is null) continue;
            var changes = r.Events.Where(e => e.EventType == ReservationHistoryEventType.Rescheduled && e.RecordedAtUtc <= t.CheckInAtUtc)
                .OrderBy(e => e.RecordedAtUtc).ToArray();
            var start = changes.LastOrDefault()?.NewStartUtc ?? r.OriginalStartUtc;
            if (start is { } scheduledStart) punctual.Add(t.CheckInAtUtc <= scheduledStart.AddMinutes(5) ? 1 : 0);
        }
        List<decimal> waits = [], starts = [], callStarts = [], services = [];
        foreach (var t in Needs("WaitToFirstCall", "WaitToServiceStart", "CallToStart") ? attended : [])
        {
            var events = t.Events.OrderBy(e => e.RecordedAtUtc).ThenBy(e => e.EventType).ToArray();
            var calls = events.Where(e => IsCall(e.EventType)).ToArray();
            var firstCall = calls.FirstOrDefault();
            if (firstCall is not null && firstCall.RecordedAtUtc >= t.CheckInAtUtc) waits.Add((decimal)(firstCall.RecordedAtUtc - t.CheckInAtUtc).TotalMinutes);
            var firstStart = events.FirstOrDefault(e => e.EventType == TicketHistoryEventType.InProgress && e.RecordedAtUtc >= t.CheckInAtUtc);
            if (firstStart is not null)
            {
                starts.Add((decimal)(firstStart.RecordedAtUtc - t.CheckInAtUtc).TotalMinutes);
                var cycleStart = events.LastOrDefault(e => e.EventType == TicketHistoryEventType.RestoredFromNoShow && e.RecordedAtUtc <= firstStart.RecordedAtUtc)?.RecordedAtUtc ?? t.CheckInAtUtc;
                var preceding = calls.LastOrDefault(e => e.RecordedAtUtc >= cycleStart && e.RecordedAtUtc <= firstStart.RecordedAtUtc);
                if (preceding is not null) callStarts.Add((decimal)(firstStart.RecordedAtUtc - preceding.RecordedAtUtc).TotalMinutes);
            }
        }
        foreach (var t in Needs("ServiceDuration") ? tickets : [])
        {
            var events = t.Events.OrderBy(e => e.RecordedAtUtc).ThenBy(e => e.EventType).ToArray();
            foreach (var completed in events.Where(e => e.EventType == TicketHistoryEventType.Completed && InWindow(LocalDate(e.RecordedAtUtc, t.TimeZoneId), w)))
            {
                var began = events.LastOrDefault(e => e.EventType == TicketHistoryEventType.InProgress && e.RecordedAtUtc <= completed.RecordedAtUtc);
                if (began is not null) services.Add((decimal)(completed.RecordedAtUtc - began.RecordedAtUtc).TotalMinutes);
            }
        }
        var completedCount = ticketEvents.Count(e => e.EventType == TicketHistoryEventType.Completed);
        var unknownStates = scheduled.LongCount(r => r.Status == null);
        var ticketUnknown = attended.LongCount(t => t.Status == null);
        var maturedTickets = Needs("TicketNoShowRate") ? attended.Where(t => t.Status != null && (t.BusinessDate < LocalDate(w.AsOfUtc, t.TimeZoneId) ||
            t.Status is TicketStatus.NoShow or TicketStatus.Cancelled or TicketStatus.Completed)).ToArray() : [];
        var metrics = new List<ReportMetric>();
        if (selectedMetric is null or "BookingsCreated") metrics.Add(Count("BookingsCreated", booked.Length, booked.Length));
        if (selectedMetric is null or "AppointmentsScheduled") metrics.Add(Count("AppointmentsScheduled", scheduled.Length, scheduled.Length));
        if (selectedMetric is null or "CancellationsByEvent") metrics.Add(Count("CancellationsByEvent", cancellation.Length, cancellation.Length));
        if (selectedMetric is null or "CancellationRateScheduledCohort") metrics.Add(Ratio("CancellationRateScheduledCohort", scheduled.Count(r => r.Status == ReservationStatus.Cancelled), scheduled.Count(r => r.Status != null), unknownStates));
        if (selectedMetric is null or "ReservationNoShowRate") metrics.Add(Ratio("ReservationNoShowRate", graceKnown.Count(r => r.Status == ReservationStatus.NoShow), graceKnown.Length,
                matured.Count(r => r.GraceMinutes == null) + unknownStates));
        if (selectedMetric is null or "TicketNoShowRate") metrics.Add(Ratio("TicketNoShowRate", maturedTickets.Count(t => t.Status == TicketStatus.NoShow), maturedTickets.Length, ticketUnknown));
        if (selectedMetric is null or "RescheduleEvents") metrics.Add(Count("RescheduleEvents", reschedules.Length, reschedules.Length));
        if (selectedMetric is null or "RescheduledReservations") metrics.Add(Count("RescheduledReservations", reschedules.Select(r => r.Id).Distinct().Count()));
        if (selectedMetric is null or "ReservationToTicketConversion") metrics.Add(Ratio("ReservationToTicketConversion", matured.Count(r => ticketIds.Contains(r.Id)), matured.Length, unknownStates));
        if (selectedMetric is null or "BookingLeadTimeMinutes") metrics.Add(Ratio("BookingLeadTimeMinutes", leads.Sum(), leads.Length, booked.Length - leads.Length));
        if (selectedMetric is null or "PunctualArrival") metrics.Add(Ratio("PunctualArrival", punctual.Sum(), punctual.Count, attended.Count(t => t.ReservationId != null) - punctual.Count));
        if (selectedMetric is null or "CheckIns") metrics.Add(CheckIns(attended.Length));
        if (selectedMetric is null or "WalkIns") metrics.Add(Count("WalkIns", attended.Count(t => t.Source == TicketSource.WalkIn)));
        if (selectedMetric is null or "WalkInShare") metrics.Add(Ratio("WalkInShare", attended.Count(t => t.Source == TicketSource.WalkIn), attended.Length));
        if (selectedMetric is null or "Waiting") metrics.Add(Count("Waiting", attended.Count(t => t.Status == TicketStatus.Waiting), attended.Length, excluded: ticketUnknown));
        if (selectedMetric is null or "Called") metrics.Add(Count("Called", attended.Count(t => t.Status == TicketStatus.Called), attended.Length, excluded: ticketUnknown));
        if (selectedMetric is null or "InProgress") metrics.Add(Count("InProgress", attended.Count(t => t.Status == TicketStatus.InProgress), attended.Length, excluded: ticketUnknown));
        if (selectedMetric is null or "TicketsCompleted") metrics.Add(Count("TicketsCompleted", completedCount, completedCount));
        if (selectedMetric is null or "TicketsCancelled") metrics.Add(Count("TicketsCancelled", attended.Count(t => t.Status == TicketStatus.Cancelled)));
        if (selectedMetric is null or "TicketsNoShow") metrics.Add(Count("TicketsNoShow", attended.Count(t => t.Status == TicketStatus.NoShow)));
        if (selectedMetric is null or "WaitToFirstCall") metrics.Add(Ratio("WaitToFirstCall", waits.Sum(), waits.Count, attended.Length - waits.Count));
        if (selectedMetric is null or "WaitToServiceStart") metrics.Add(Ratio("WaitToServiceStart", starts.Sum(), starts.Count, attended.Length - starts.Count));
        if (selectedMetric is null or "CallToStart") metrics.Add(Ratio("CallToStart", callStarts.Sum(), callStarts.Count, attended.Length - callStarts.Count));
        if (selectedMetric is null or "ServiceDuration") metrics.Add(Ratio("ServiceDuration", services.Sum(), services.Count, completedCount - services.Count));
        if (selectedMetric is null or "CallAttempts") metrics.Add(Count("CallAttempts", ticketEvents.Count(e => IsCall(e.EventType))));
        if (selectedMetric is null or "Recalls") metrics.Add(Count("Recalls", ticketEvents.Count(e => e.EventType == TicketHistoryEventType.Recalled)));
        if (selectedMetric is null or "OperationalExceptions") metrics.Add(Count("OperationalExceptions", ticketEvents.Count(e => e.EventType is TicketHistoryEventType.ForceCheckIn or TicketHistoryEventType.ManualCalled or
                TicketHistoryEventType.CallNoResponse or TicketHistoryEventType.OperationalDayEnded)));
        if (selectedMetric is null or "CapacityMinutes") metrics.Add(Missing("CapacityMinutes", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"));
        if (selectedMetric is null or "UnusedCapacityMinutes") metrics.Add(Missing("UnusedCapacityMinutes", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"));
        if (selectedMetric is null or "MaximumDailyPatientCapacity") metrics.Add(Missing("MaximumDailyPatientCapacity", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"));
        if (selectedMetric is null or "BookedUtilization") metrics.Add(Missing("BookedUtilization", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"));
        if (selectedMetric is null or "ActualServiceUtilization") metrics.Add(Missing("ActualServiceUtilization", ReportDataStatus.NotMeasured, "Report.HistoricalCapacityNotRecorded"));
        if (selectedMetric is null or "SegmentQuotaUtilization") metrics.Add(Missing("SegmentQuotaUtilization", ReportDataStatus.NotMeasured, "Report.HistoricalQuotaNotRecorded"));
        return metrics;
    }
    public static bool IsCall(TicketHistoryEventType type) => type is TicketHistoryEventType.Called or TicketHistoryEventType.Recalled or TicketHistoryEventType.ManualCalled;
    public static bool InWindow(DateOnly date, ReportingWindow w) => date >= w.FromDate && date <= w.ToDate;
    public static DateOnly LocalDate(DateTime utc, string zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(zone)));
}

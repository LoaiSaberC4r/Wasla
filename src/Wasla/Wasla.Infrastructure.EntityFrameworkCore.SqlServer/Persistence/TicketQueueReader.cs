using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Tickets.Common;
using Wasla.Domain.Payments;
using Wasla.Domain.Tickets;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class TicketQueueReader(WaslaDbContext dbContext) : ITicketQueueReader
{
    public Task<bool> HasOpenTicketAsync(
        Guid patientId,
        Guid doctorPracticeId,
        CancellationToken cancellationToken = default)
        => dbContext.Tickets.AsNoTracking().AnyAsync(
            item => item.PatientId == patientId &&
                    item.DoctorPracticeId == doctorPracticeId &&
                    (item.Status == TicketStatus.Waiting ||
                     item.Status == TicketStatus.Called ||
                     item.Status == TicketStatus.InProgress ||
                     item.Status == TicketStatus.NoShow && item.IsOperationallyOpen),
            cancellationToken);

    public Task<bool> HasCalledOrInProgressAsync(
        Guid doctorPracticeId,
        CancellationToken cancellationToken = default)
        => dbContext.Tickets.AsNoTracking().AnyAsync(
            item => item.DoctorPracticeId == doctorPracticeId &&
                    (item.Status == TicketStatus.Called || item.Status == TicketStatus.InProgress),
            cancellationToken);

    public Task<bool> HasInProgressAsync(
        Guid doctorPracticeId,
        Guid? exceptTicketId,
        CancellationToken cancellationToken = default)
        => dbContext.Tickets.AsNoTracking().AnyAsync(
            item => item.DoctorPracticeId == doctorPracticeId &&
                    item.Status == TicketStatus.InProgress &&
                    (!exceptTicketId.HasValue || item.Id != exceptTicketId.Value),
            cancellationToken);

    public Task<Guid?> FindNextWaitingTicketIdAsync(
        Guid doctorPracticeId,
        DateOnly businessDate,
        CancellationToken cancellationToken = default)
        => OrderedWaiting(doctorPracticeId, businessDate)
            .Select(item => (Guid?)item.Ticket.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<int> CountInProgressTransitionsAfterAsync(
        Guid doctorPracticeId,
        DateOnly businessDate,
        DateTime afterUtc,
        CancellationToken cancellationToken = default)
        => dbContext.Tickets.AsNoTracking().CountAsync(
            item => item.DoctorPracticeId == doctorPracticeId &&
                    item.BusinessDate == businessDate &&
                    item.InProgressOnUtc.HasValue &&
                    item.InProgressOnUtc.Value > afterUtc,
            cancellationToken);

    public async Task<TicketDetailsResponse?> GetDetailsAsync(
        Guid ticketId,
        CancellationToken cancellationToken = default)
    {
        var ticket = await dbContext.AllTickets
            .SingleOrDefaultAsync(item => item.Id == ticketId, cancellationToken);
        if (ticket is null)
        {
            return null;
        }

        var location = await dbContext.TicketRegistry.AsNoTracking().SingleOrDefaultAsync(x => x.Id == ticketId, cancellationToken);
        var attempts = await dbContext.AllTicketCallAttempts.Where(x => x.TicketId == ticketId).OrderBy(x => x.CallCycle).ThenBy(x => x.AttemptNumber).ToArrayAsync(cancellationToken);
        var history = await dbContext.AllTicketHistories.Where(x => x.TicketId == ticketId).OrderByDescending(x => x.OccurredOnUtc).ThenByDescending(x => x.Id).Take(201).ToArrayAsync(cancellationToken);
        var names = await (from patient in dbContext.Patients.AsNoTracking()
            join practice in dbContext.DoctorPractices.AsNoTracking()
                on ticket.DoctorPracticeId equals practice.Id
            join doctor in dbContext.Doctors.AsNoTracking()
                on ticket.DoctorId equals doctor.Id
            where patient.Id == ticket.PatientId
            select new
            {
                PatientNameAr = patient.NameAr,
                PatientNameEn = patient.NameEn,
                PracticeNameAr = practice.NameAr,
                PracticeNameEn = practice.NameEn,
                DoctorNameAr = doctor.NameAr,
                DoctorNameEn = doctor.NameEn
            }).SingleAsync(cancellationToken);
        var patientsAhead = await CountPatientsAheadAsync(ticket, cancellationToken);
        var payment = await dbContext.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TicketId == ticket.Id, cancellationToken);
        var refund = payment is null
            ? null
            : await dbContext.Refunds.AsNoTracking()
                .SingleOrDefaultAsync(item => item.PaymentId == payment.Id, cancellationToken);
        var neverStarted = ticket.Status == TicketStatus.Cancelled &&
            ticket.InProgressOnUtc is null &&
            !await dbContext.AllTicketHistories.AnyAsync(
                item => item.TicketId == ticket.Id &&
                        item.EventType == TicketHistoryEventType.InProgress,
                cancellationToken);
        var refundableAmount = payment is not null && refund is null &&
                               ticket.Status == TicketStatus.Cancelled && neverStarted &&
                               payment.Status == PaymentStatus.Paid && payment.Amount > 0 &&
                               payment.Amount == ticket.PriceSnapshot &&
                               payment.CurrencyCode == "EGP"
            ? payment.Amount
            : 0m;
        var encounter = await dbContext.MedicalEncounters.AsNoTracking().Where(e => e.TicketId == ticket.Id)
            .Select(e => new { e.Id, e.RowVersion }).SingleOrDefaultAsync(cancellationToken);
        return new TicketDetailsResponse(
            ticket.Id,
            ticket.TicketNumber,
            ticket.Status,
            ticket.Source,
            ticket.DoctorId,
            names.DoctorNameAr,
            names.DoctorNameEn,
            ticket.DoctorPracticeId,
            names.PracticeNameAr,
            names.PracticeNameEn,
            ticket.PatientId,
            names.PatientNameAr,
            names.PatientNameEn,
            ticket.ReservationId,
            ticket.BusinessDate,
            ticket.SegmentId,
            ticket.SegmentNameArSnapshot,
            ticket.SegmentNameEnSnapshot,
            ticket.SegmentPrioritySnapshot,
            ticket.VisitTypeId,
            ticket.VisitTypeCodeSnapshot,
            ticket.VisitTypeNameArSnapshot,
            ticket.VisitTypeNameEnSnapshot,
            ticket.PriceSnapshot,
            ticket.CheckInTimeUtc,
            ticket.QueueOrderTimeUtc,
            patientsAhead,
            ticket.IsFastTrack,
            ticket.LastUpdatedOnUtc,
            attempts.Select(item => new TicketAttemptResponse(
                    item.CallCycle,
                    item.AttemptNumber,
                    item.Outcome,
                    item.CalledOnUtc,
                    item.OutcomeRecordedOnUtc))
                .ToArray(),
            TicketRowVersion(ticket.RowVersion),
            CanRefund: false,
            IsRefunded: refund is not null,
            RefundableAmount: refundableAmount,
            CurrencyCode: payment?.CurrencyCode ?? "EGP",
            PaymentId: payment?.Id,
            PaymentTransactionNumber: payment?.TransactionNumber,
            RefundId: refund?.Id,
            RefundTransactionNumber: refund?.TransactionNumber,
            MedicalEncounterId: encounter?.Id,
            FollowUpEligibilityId: ticket.FollowUpEligibilityId,
            MedicalEncounterRowVersion: encounter is null ? null : Convert.ToBase64String(encounter.RowVersion),
            PrescriptionId: encounter is null ? null : await dbContext.Prescriptions.AsNoTracking().Where(p => p.MedicalEncounterId == encounter.Id).Select(p => (Guid?)p.Id).SingleOrDefaultAsync(cancellationToken),
            IsArchived: location?.IsArchived == true, ArchivedAtUtc: location?.ArchivedAtUtc,
            OperationalCapabilities: location?.IsArchived == true || ticket.Status == TicketStatus.NoShow && !ticket.IsOperationallyOpen ? new(false, false, false, false) : null,
            Timeline: history.Take(200).OrderBy(x => x.OccurredOnUtc).ThenBy(x => x.Id).Select(x => new TicketTimelineItem(x.Id, x.EventType.ToString(), x.OccurredOnUtc, x.ReasonCode)).ToArray(),
            PatientsAheadNowIsCurrent: location?.IsArchived != true, TimelineHasMore: history.Length > 200);
    }

    public async Task<PracticeQueueResponse> GetPracticeQueueAsync(
        Guid doctorPracticeId,
        DateOnly businessDate,
        CancellationToken cancellationToken = default)
    {
        var active = await ProjectQueue(QueueWithPatient().Where(item =>
                item.Ticket.DoctorPracticeId == doctorPracticeId &&
                (item.Ticket.Status == TicketStatus.Called || item.Ticket.Status == TicketStatus.InProgress)))
            .ToArrayAsync(cancellationToken);
        var waiting = await ProjectQueue(OrderedWaiting(doctorPracticeId, businessDate))
            .ToArrayAsync(cancellationToken);
        var noShow = await ProjectQueue(QueueWithPatient().Where(item =>
                item.Ticket.DoctorPracticeId == doctorPracticeId &&
                item.Ticket.BusinessDate == businessDate && item.Ticket.Status == TicketStatus.NoShow)
            .OrderByDescending(item => item.Ticket.NoShowOnUtc))
            .ToArrayAsync(cancellationToken);

        return new PracticeQueueResponse(
            doctorPracticeId,
            businessDate,
            active.SingleOrDefault(item => item.Status == TicketStatus.InProgress),
            active.SingleOrDefault(item => item.Status == TicketStatus.Called),
            waiting,
            noShow);
    }

    public async Task<IReadOnlyList<MyActiveTicketResponse>> ListPatientActiveAsync(
        Guid patientId,
        CancellationToken cancellationToken = default)
    {
        var tickets = await (from ticket in dbContext.Tickets.AsNoTracking()
            join practice in dbContext.DoctorPractices.AsNoTracking()
                on ticket.DoctorPracticeId equals practice.Id
            join doctor in dbContext.Doctors.AsNoTracking()
                on ticket.DoctorId equals doctor.Id
            where ticket.PatientId == patientId &&
                  (ticket.Status == TicketStatus.Waiting ||
                   ticket.Status == TicketStatus.Called ||
                   ticket.Status == TicketStatus.InProgress ||
                   ticket.Status == TicketStatus.NoShow)
            orderby ticket.LastUpdatedOnUtc descending, ticket.Id
            select new ActiveTicketProjection(
                ticket.Id, ticket.TicketNumber, ticket.Status, ticket.DoctorPracticeId, ticket.DoctorId, ticket.LastUpdatedOnUtc,
                practice.NameAr,
                practice.NameEn,
                doctor.NameAr,
                doctor.NameEn)).ToArrayAsync(cancellationToken);

        var waitingTickets = tickets.Where(item => item.Status == TicketStatus.Waiting).ToArray();
        var positions = new Dictionary<Guid, int>();
        foreach (var practiceBatch in waitingTickets.Select(item => item.PracticeId).Distinct().Chunk(200))
        {
            var patientWaiting = dbContext.Tickets.Where(item => item.PatientId == patientId && item.Status == TicketStatus.Waiting);
            var queue = await OrderWaiting(QueueWithPatient().Where(item =>
                    item.Ticket.Status == TicketStatus.Waiting && practiceBatch.Contains(item.Ticket.DoctorPracticeId) &&
                    patientWaiting.Any(target => target.DoctorPracticeId == item.Ticket.DoctorPracticeId &&
                        target.BusinessDate == item.Ticket.BusinessDate)))
                .Select(item => new { item.Ticket.Id, item.Ticket.DoctorPracticeId, item.Ticket.BusinessDate, item.Ticket.PatientId })
                .ToArrayAsync(cancellationToken);
            // Active consultations are practice-wide, including ones carried over from an earlier day.
            var activeCounts = await dbContext.Tickets.AsNoTracking()
                .Where(item => practiceBatch.Contains(item.DoctorPracticeId) &&
                    (item.Status == TicketStatus.Called || item.Status == TicketStatus.InProgress))
                .GroupBy(item => item.DoctorPracticeId)
                .Select(group => new { PracticeId = group.Key, Count = group.Count() })
                .ToDictionaryAsync(item => item.PracticeId, item => item.Count, cancellationToken);
            foreach (var group in queue.GroupBy(item => (item.DoctorPracticeId, item.BusinessDate)))
            {
                var position = activeCounts.GetValueOrDefault(group.Key.DoctorPracticeId);
                foreach (var item in group)
                {
                    if (item.PatientId == patientId)
                        positions[item.Id] = position;
                    position++;
                }
            }
        }

        return tickets.Select(item => new MyActiveTicketResponse(
                item.Id,
                item.TicketNumber,
                item.Status,
                item.PracticeId,
                item.PracticeNameAr,
                item.PracticeNameEn,
                item.DoctorId,
                item.DoctorNameAr,
                item.DoctorNameEn,
                item.Status == TicketStatus.Waiting ? positions.GetValueOrDefault(item.Id) : 0,
                item.LastUpdatedOnUtc)).ToArray();
    }

    private IQueryable<QueueProjection> OrderedWaiting(
        Guid doctorPracticeId,
        DateOnly businessDate)
        => OrderWaiting(QueueWithPatient().Where(item =>
            item.Ticket.DoctorPracticeId == doctorPracticeId && item.Ticket.BusinessDate == businessDate &&
            item.Ticket.Status == TicketStatus.Waiting));

    private IQueryable<QueueProjection> QueueWithPatient()
        => from ticket in dbContext.Tickets.AsNoTracking()
            join patient in dbContext.Patients.AsNoTracking()
                on ticket.PatientId equals patient.Id
            select new QueueProjection { Ticket = ticket, PatientNameAr = patient.NameAr, PatientNameEn = patient.NameEn };

    private static IQueryable<QueueProjection> OrderWaiting(IQueryable<QueueProjection> queue)
        => queue.OrderByDescending(item => item.Ticket.IsFastTrack)
            .ThenBy(item => item.Ticket.IsFastTrack ? item.Ticket.FastTrackGrantedOnUtc : null)
            .ThenByDescending(item => item.Ticket.IsFastTrack ? int.MinValue : item.Ticket.SegmentPrioritySnapshot)
            .ThenBy(item => item.Ticket.IsFastTrack ? DateTime.MinValue : item.Ticket.QueueOrderTimeUtc)
            .ThenBy(item => item.Ticket.IsFastTrack ? string.Empty : item.PatientNameAr)
            .ThenBy(item => item.Ticket.TicketNumber)
            .ThenBy(item => item.Ticket.Id);

    private async Task<int> CountPatientsAheadAsync(
        Ticket ticket,
        CancellationToken cancellationToken)
    {
        if (ticket.Status != TicketStatus.Waiting)
        {
            return 0;
        }

        var orderedIds = await OrderedWaiting(ticket.DoctorPracticeId, ticket.BusinessDate)
            .Select(item => item.Ticket.Id)
            .ToArrayAsync(cancellationToken);
        var index = Array.IndexOf(orderedIds, ticket.Id);
        if (index < 0)
        {
            return 0;
        }

        var activeConsultation = await dbContext.Tickets.AsNoTracking().CountAsync(
            item => item.DoctorPracticeId == ticket.DoctorPracticeId &&
                    (item.Status == TicketStatus.Called || item.Status == TicketStatus.InProgress),
            cancellationToken);
        return index + activeConsultation;
    }

    private static IQueryable<PracticeQueueTicketResponse> ProjectQueue(IQueryable<QueueProjection> queue)
        => queue.Select(item => new PracticeQueueTicketResponse(
            item.Ticket.Id, item.Ticket.TicketNumber, item.Ticket.Status, item.Ticket.PatientId,
            item.PatientNameAr, item.PatientNameEn, item.Ticket.SegmentNameArSnapshot, item.Ticket.SegmentNameEnSnapshot,
            item.Ticket.SegmentPrioritySnapshot, item.Ticket.VisitTypeCodeSnapshot, item.Ticket.VisitTypeNameArSnapshot,
            item.Ticket.VisitTypeNameEnSnapshot, item.Ticket.CheckInTimeUtc, item.Ticket.QueueOrderTimeUtc,
            item.Ticket.IsFastTrack, item.Ticket.CallCycle,
            item.Ticket.CallAttempts.Count(attempt => attempt.CallCycle == item.Ticket.CallCycle),
            item.Ticket.CallAttempts.Where(attempt => attempt.CallCycle == item.Ticket.CallCycle)
                .OrderByDescending(attempt => attempt.AttemptNumber).Select(attempt => (TicketCallAttemptOutcome?)attempt.Outcome)
                .FirstOrDefault(),
            TicketRowVersion(item.Ticket.RowVersion)));

    private static string TicketRowVersion(byte[] value) => Convert.ToBase64String(value);

    private sealed class QueueProjection
    {
        public required Ticket Ticket { get; init; }
        public required string PatientNameAr { get; init; }
        public string? PatientNameEn { get; init; }
    }

    private sealed record ActiveTicketProjection(
        Guid Id,
        int TicketNumber,
        TicketStatus Status,
        Guid PracticeId,
        Guid DoctorId,
        DateTime LastUpdatedOnUtc,
        string PracticeNameAr,
        string? PracticeNameEn,
        string DoctorNameAr,
        string? DoctorNameEn);
}

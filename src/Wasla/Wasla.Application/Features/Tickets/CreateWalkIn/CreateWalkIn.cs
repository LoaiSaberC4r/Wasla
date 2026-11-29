using Wasla.Application.Features.PatientIdentityMatching;
using Wasla.Application.Features.Archives;
using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Persistence;
using BuildingBlock.Application.Repositories;
using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using FluentValidation;
using Wasla.Application.Features.Tickets.Common;
using Wasla.Application.Features.Finance.Common;
using Wasla.Application.Persistence;
using Wasla.Domain.Common;
using Wasla.Domain.Doctors;
using Wasla.Domain.Patients;
using Wasla.Domain.Payments;
using Wasla.Domain.Resources;
using Wasla.Domain.Practices;
using Wasla.Domain.Reservations;
using Wasla.Domain.Security;
using Wasla.Domain.Tickets;
using Wasla.Domain.Clinical;
using Wasla.Application.Features.Clinical;
using Wasla.Application.Features.Subscriptions;

namespace Wasla.Application.Features.Tickets.CreateWalkIn;

public sealed record CreateWalkInCommand(
    Guid PracticeId,
    Guid PatientId,
    Guid SegmentId,
    Guid VisitTypeId,
    decimal PaidAmount,
    string IdempotencyKey,
    PaymentMethod PaymentMethod = PaymentMethod.LegacyUnspecified,
    string? ReferenceNumber = null,
    string? Notes = null,
    Guid? FollowUpEligibilityId = null,
    string? FollowUpEligibilityRowVersion = null, Guid? PatientIdentityAttestationId = null)
    : ICommand<TicketDetailsResponse>, ITransactionalCommand<WaslaWritePersistence>;

internal sealed class CreateWalkInCommandValidator : AbstractValidator<CreateWalkInCommand>
{
    public CreateWalkInCommandValidator()
    {
        RuleFor(command => command.PracticeId).NotEmpty();
        RuleFor(command => command.PatientId).NotEmpty();
        RuleFor(command => command.SegmentId).NotEmpty();
        RuleFor(command => command.VisitTypeId).NotEmpty();
        RuleFor(command => command.PaidAmount).GreaterThan(0);
        RuleFor(command => command.PaymentMethod)
            .Must(FinancialPolicy.IsSelectableMethod)
            .WithMessage(_ => ErrorMessage.GetString("PaymentUnsupportedMethod"));
        RuleFor(command => command.ReferenceNumber).MaximumLength(200);
        RuleFor(command => command.Notes).MaximumLength(1000);
        RuleFor(command => command.IdempotencyKey).NotEmpty().MaximumLength(200);
    }
}

internal sealed class CreateWalkInCommandHandler(
    TicketAccessService access,
    FollowUpWorkflow followUp,
    IUnitOfWork<WaslaWritePersistence> unitOfWork,
    ITicketQueueLock queueLock,
    ITicketNumberAllocator numberAllocator,
    IFinancialNumberAllocator financialNumberAllocator,
    ITicketQueueReader queueReader,
    IReservationNoShowRuntimeReader reservationNoShowReader,
    IDateTimeProvider clock, ArchiveTicketReplay archiveReplay, PatientIdentityReuseGuard identityReuse, ISubscriptionDataStore subscriptions,
    ISubscriptionEntitlementService entitlements)
    : ICommandHandler<CreateWalkInCommand, TicketDetailsResponse>
{
    public async Task<Result<TicketDetailsResponse>> Handle(
        CreateWalkInCommand request,
        CancellationToken cancellationToken)
    {
        var actor = await access.AuthorizeReceptionAsync(
            request.PracticeId, PermissionNames.PracticeTicketsCreateWalkIn, cancellationToken);
        if (actor.IsFailure)
        {
            return Result<TicketDetailsResponse>.Fail(actor.Errors);
        }

        var paymentAccess = await access.AuthorizeReceptionAsync(
            request.PracticeId, PermissionNames.PracticeTicketsRecordPayment, cancellationToken);
        if (paymentAccess.IsFailure)
        {
            return Result<TicketDetailsResponse>.Fail(paymentAccess.Errors);
        }

        var key = TicketIdempotency.ValidateKey(request.IdempotencyKey);
        if (key.IsFailure)
        {
            return Result<TicketDetailsResponse>.Fail(key.Errors);
        }

        var archivedReplay = await archiveReplay.TryAsync(actor.Value.ApplicationUserId, "CreateWalkIn", key.Value,
            FinancialWriteIdempotency.Fingerprint(request.PracticeId, request.PatientId, request.SegmentId, request.VisitTypeId,
                request.PaidAmount, request.PaymentMethod, request.ReferenceNumber?.Trim(), request.Notes?.Trim(), request.FollowUpEligibilityId, request.FollowUpEligibilityRowVersion),
            request.PracticeId, cancellationToken);
        if (archivedReplay != null) return archivedReplay;

        var practice = await unitOfWork.WriteRepository<DoctorPractice>()
            .GetByIdAsync(request.PracticeId, cancellationToken);
        var configuration = await unitOfWork.WriteRepository<DoctorPracticeConfiguration>()
            .GetByPropertyAsync(item => item.DoctorPracticeId == request.PracticeId, cancellationToken);
        var doctor = practice is null
            ? null
            : await unitOfWork.WriteRepository<Doctor>().GetByIdAsync(practice.DoctorId, cancellationToken);
        if (practice is null || !practice.IsActive || configuration is null || !configuration.AllowWalkIn ||
            doctor is null || doctor.ApprovalStatus != DoctorApprovalStatus.Approved)
        {
            return Result<TicketDetailsResponse>.Fail(
                configuration is { AllowWalkIn: false }
                    ? TicketErrors.WalkInNotAllowed
                    : TicketErrors.PracticeUnavailable);
        }

        var patient = await unitOfWork.WriteRepository<Patient>()
            .GetByIdAsync(request.PatientId, cancellationToken);
        var segment = await unitOfWork.WriteRepository<DoctorPracticeSegment>()
            .GetByIdAsync(request.SegmentId, cancellationToken);
        var visitType = await unitOfWork.WriteRepository<DoctorPracticeVisitType>()
            .GetByIdAsync(request.VisitTypeId, cancellationToken);
        var price = await unitOfWork.WriteRepository<DoctorPracticeSegmentVisitTypePrice>()
            .GetByPropertyAsync(item => item.DoctorPracticeId == request.PracticeId &&
                item.SegmentId == request.SegmentId && item.VisitTypeId == request.VisitTypeId,
                cancellationToken);
        if (patient is null || segment is null || !segment.IsActive ||
            segment.DoctorPracticeId != request.PracticeId || visitType is null || !visitType.IsActive ||
            visitType.DoctorPracticeId != request.PracticeId ||
            !Enum.IsDefined(visitType.Type) || price is null)
        {
            return Result<TicketDetailsResponse>.Fail(TicketErrors.InvalidCatalog);
        }

        if (request.PaidAmount != price.Price)
        {
            return Result<TicketDetailsResponse>.Fail(TicketErrors.PaymentRequired);
        }

        var nowUtc = EnsureUtc(clock.UtcNow);
        var businessDate = TicketBusinessClock.CurrentBusinessDate(nowUtc, configuration.TimeZoneId);
        await queueLock.AcquirePatientPracticeAsync(
            request.PatientId, request.PracticeId, cancellationToken);
        await queueLock.AcquirePracticeDayAsync(
            request.PracticeId, businessDate, cancellationToken);
        await queueLock.AcquireIdempotencyAsync(
            actor.Value.ApplicationUserId, "CreateWalkIn", key.Value, cancellationToken);

        var idempotencyRepository = unitOfWork.WriteRepository<TicketIdempotencyRecord>();
        var idempotency = await TicketIdempotency.BeginAsync(
            idempotencyRepository,
            actor.Value.ApplicationUserId,
            "CreateWalkIn",
            key.Value,
            FinancialWriteIdempotency.Fingerprint(
                request.PracticeId, request.PatientId, request.SegmentId,
                request.VisitTypeId, request.PaidAmount, request.PaymentMethod,
                request.ReferenceNumber?.Trim(), request.Notes?.Trim(), request.FollowUpEligibilityId, request.FollowUpEligibilityRowVersion),
            nowUtc,
            cancellationToken);
        if (idempotency.IsFailure)
        {
            return Result<TicketDetailsResponse>.Fail(idempotency.Errors);
        }

        if (idempotency.Value.ExistingTicketId is { } existingId)
        {
            return await LoadDetailsAsync(existingId, cancellationToken);
        }

        var identity = await identityReuse.ValidateAsync(request.PatientId, request.PracticeId, actor.Value.ApplicationUserId, request.PatientIdentityAttestationId, cancellationToken);
        if (identity.IsFailure) return Result<TicketDetailsResponse>.Fail(identity.Errors);

        var followUpSelection = await followUp.ValidateSelectionAsync(request.FollowUpEligibilityId, visitType.Type,
            request.PatientId, request.PracticeId, doctor.Id, businessDate, cancellationToken);
        if (followUpSelection.IsFailure) return Result<TicketDetailsResponse>.Fail(followUpSelection.Errors);
        if (followUpSelection.Value is { } selectedEligibility)
        {
            var eligibilityAccess = await access.AuthorizeReceptionAsync(request.PracticeId,
                PermissionNames.FollowUpEligibilityViewBookingEligibility, cancellationToken);
            if (eligibilityAccess.IsFailure) return Result<TicketDetailsResponse>.Fail(eligibilityAccess.Errors);
            if (request.FollowUpEligibilityRowVersion is not null &&
                !TicketRowVersion.Matches(selectedEligibility.RowVersion, request.FollowUpEligibilityRowVersion))
                return Result<TicketDetailsResponse>.Fail(FollowUpErrors.ConcurrencyConflict);
        }

        if (await reservationNoShowReader.HasSameDayNoShowAsync(
                request.PatientId, request.PracticeId, businessDate, cancellationToken))
        {
            return Result<TicketDetailsResponse>.Fail(ReservationErrors.SameDayNoShowBookingBlocked);
        }

        if (await queueReader.HasOpenTicketAsync(
                request.PatientId, request.PracticeId, cancellationToken))
        {
            return Result<TicketDetailsResponse>.Fail(TicketErrors.OpenTicketExists);
        }

        var ticketNumber = await numberAllocator.AllocateNextAsync(
            request.PracticeId, businessDate, cancellationToken);
        var paymentNumber = await financialNumberAllocator.AllocateNextAsync(
            request.PracticeId, businessDate, FinancialTransactionType.Payment, cancellationToken);
        var ticketId = Guid.NewGuid();
        var ticket = Ticket.CreateWalkIn(new TicketCreationSnapshot(
            ticketId,
            practice.DoctorId,
            request.PracticeId,
            request.PatientId,
            null,
            businessDate,
            ticketNumber,
            TicketSource.WalkIn,
            segment.Id,
            segment.NameAr,
            segment.NameEn,
            segment.EffectivePriority(await entitlements.AdvancedSchedulingAsync(doctor.Id, request.PracticeId, cancellationToken)),
            visitType.Id,
            visitType.Type.ToString(),
            visitType.NameAr,
            visitType.NameEn,
            price.Price,
            configuration.TimeZoneId,
            nowUtc,
            nowUtc,
            CheckInMode.WalkIn,
            actor.Value.ApplicationUserId,
            null, request.FollowUpEligibilityId));
        if (ticket.IsFailure)
        {
            return Result<TicketDetailsResponse>.Fail(ticket.Errors);
        }

        var payment = Payment.RecordPaid(new PaymentRecordSnapshot(
            Guid.NewGuid(), practice.DoctorId, request.PracticeId, request.PatientId,
            null, ticketId, request.PaidAmount, price.Price,
            paymentNumber.TransactionNumber, paymentNumber.SequenceNumber,
            businessDate, request.PaymentMethod, request.ReferenceNumber, request.Notes,
            actor.Value.ApplicationUserId, nowUtc));
        if (payment.IsFailure)
        {
            return Result<TicketDetailsResponse>.Fail(payment.Errors);
        }

        if (followUpSelection.Value is { } eligibility)
        {
            var claim = eligibility.Reserve(null, ticketId, businessDate, businessDate, actor.Value.ApplicationUserId, nowUtc);
            if (claim.IsFailure) return Result<TicketDetailsResponse>.Fail(claim.Errors);
        }
        identity.Value?.Associate(null, ticket.Value.Id, clock.UtcNow);
        var allocation = await subscriptions.AllocationAsync(request.PracticeId, cancellationToken);
        var covered = allocation is null ? null : await subscriptions.EffectivePeriodAsync(allocation.SubscriptionContractId, clock.UtcNow, cancellationToken);
        if (allocation is null || covered is null) return Result<TicketDetailsResponse>.Fail(Wasla.Domain.Subscriptions.SubscriptionErrors.Denied("PracticeCommerciallyInactive"));
        subscriptions.Add(new Wasla.Domain.Subscriptions.ReservationCommercialProvenance(ticket.Value.Id, covered.DoctorId, request.PracticeId, allocation.Id,
            covered.SubscriptionContractId, covered.Id, clock.UtcNow, covered.Terms, Wasla.Domain.Subscriptions.CommercialCommitmentKind.WalkInTicket));
        await unitOfWork.WriteRepository<Ticket>().AddAsync(ticket.Value, cancellationToken);
        await unitOfWork.WriteRepository<Payment>().AddAsync(payment.Value, cancellationToken);
        idempotency.Value.Record!.Complete(ticketId, nowUtc);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return await LoadDetailsAsync(ticketId, cancellationToken);
    }

    private async Task<Result<TicketDetailsResponse>> LoadDetailsAsync(
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        var details = await queueReader.GetDetailsAsync(ticketId, cancellationToken);
        return details is null
            ? Result<TicketDetailsResponse>.Fail(TicketErrors.NotFound)
            : Result<TicketDetailsResponse>.Ok(details);
    }

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
}

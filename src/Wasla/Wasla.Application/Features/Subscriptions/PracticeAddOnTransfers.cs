using System.Text.Json;
using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Persistence;
using BuildingBlock.Domain.Results;
using FluentValidation;
using Wasla.Application.Features.Doctors;
using Wasla.Application.Persistence;
using Wasla.Domain.Common;
using Wasla.Domain.Subscriptions;

namespace Wasla.Application.Features.Subscriptions;

public sealed record PracticeTransferQuoteView(PracticeTransferQuote Quote, string QuoteVersion, DateTime? ExpiresAtUtc);
public sealed record PracticeTransferView(Guid Id, PracticeTransferQuoteView Accepted, string RowVersion,
    DateTime CreatedOnUtc, DateTime? ConfirmedOnUtc, Guid? ResultAllocationId, PracticeAddOnTransferStatus Status, DateTime? ClosedOnUtc);
public sealed record PracticeTransferPage(IReadOnlyList<PracticeTransferView> Items, int Total, int Page, int Size);
public sealed record QuotePracticeTransfer(Guid PracticeId, PracticeTransferSelection Selection) : IQuery<PracticeTransferQuoteView>;
public sealed record ListPracticeTransfers(bool Admin, int Page = 1, int Size = 20) : IQuery<PracticeTransferPage>;
public sealed record PracticeTransferReplacement(Guid RequestId, string RowVersion);
public sealed record SubmitPracticeTransfer(Guid PracticeId, PracticeTransferSelection Selection, string QuoteVersion, string Key,
    PracticeTransferReplacement? Replaces = null)
    : ICommand<PracticeTransferView>, ITransactionalCommand<WaslaWritePersistence>;
public sealed record CancelPracticeTransfer(Guid RequestId, string RowVersion, string Key)
    : ICommand<PracticeTransferView>, ITransactionalCommand<WaslaWritePersistence>;
public sealed record ConfirmPracticeTransfer(Guid RequestId, string RowVersion, string QuoteVersion, decimal AmountReceived,
    string Key, DateTime? PaidAtUtc = null, string? Reference = null)
    : ICommand<PracticeTransferView>, ITransactionalCommand<WaslaWritePersistence>;

internal sealed class PracticeTransferSelectionValidator : AbstractValidator<PracticeTransferSelection>
{
    public PracticeTransferSelectionValidator()
    {
        RuleFor(x => x.TargetContractId).NotEmpty();
        RuleFor(x => x.AllocationVersion).Must(RowVersionCodec.IsValid);
        RuleFor(x => x.ContinuedReceptionIds).NotNull().Must(x => x is { Count: <= 10 } && x.Distinct().Count() == x.Count);
        RuleFor(x => x.RetainedAddOnCodes).NotNull().Must(x => x is { Count: <= 6 } && x.Distinct(StringComparer.Ordinal).Count() == x.Count);
        RuleForEach(x => x.RetainedAddOnCodes).NotEmpty().MaximumLength(100);
    }
}

internal sealed class QuotePracticeTransferValidator : AbstractValidator<QuotePracticeTransfer>
{
    public QuotePracticeTransferValidator()
    {
        RuleFor(x => x.PracticeId).NotEmpty();
        RuleFor(x => x.Selection).NotNull().SetValidator(new PracticeTransferSelectionValidator());
    }
}

internal sealed class SubmitPracticeTransferValidator : AbstractValidator<SubmitPracticeTransfer>
{
    public SubmitPracticeTransferValidator()
    {
        RuleFor(x => x.PracticeId).NotEmpty();
        RuleFor(x => x.Selection).NotNull().SetValidator(new PracticeTransferSelectionValidator());
        RuleFor(x => x.QuoteVersion).NotEmpty().Length(64);
        RuleFor(x => x.Key).NotEmpty().MaximumLength(150);
        When(x => x.Replaces is not null, () =>
        {
            RuleFor(x => x.Replaces!.RequestId).NotEmpty();
            RuleFor(x => x.Replaces!.RowVersion).Must(RowVersionCodec.IsValid);
        });
    }
}

internal sealed class CancelPracticeTransferValidator : AbstractValidator<CancelPracticeTransfer>
{
    public CancelPracticeTransferValidator()
    {
        RuleFor(x => x.RequestId).NotEmpty();
        RuleFor(x => x.RowVersion).Must(RowVersionCodec.IsValid);
        RuleFor(x => x.Key).NotEmpty().MaximumLength(150);
    }
}

internal sealed class ConfirmPracticeTransferValidator : AbstractValidator<ConfirmPracticeTransfer>
{
    public ConfirmPracticeTransferValidator()
    {
        RuleFor(x => x.RequestId).NotEmpty();
        RuleFor(x => x.RowVersion).Must(RowVersionCodec.IsValid);
        RuleFor(x => x.QuoteVersion).NotEmpty().Length(64);
        RuleFor(x => x.AmountReceived).GreaterThan(0);
        RuleFor(x => x.Key).NotEmpty().MaximumLength(150);
        RuleFor(x => x.Reference).MaximumLength(200);
    }
}

internal sealed class ListPracticeTransfersValidator : AbstractValidator<ListPracticeTransfers>
{
    public ListPracticeTransfersValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, 1_000_000);
        RuleFor(x => x.Size).InclusiveBetween(1, 100);
    }
}

internal sealed class PracticeTransferHandlers(PracticeSubscriptionAllocationService service) :
    IQueryHandler<QuotePracticeTransfer, PracticeTransferQuoteView>, IQueryHandler<ListPracticeTransfers, PracticeTransferPage>,
    ICommandHandler<SubmitPracticeTransfer, PracticeTransferView>, ICommandHandler<ConfirmPracticeTransfer, PracticeTransferView>,
    ICommandHandler<CancelPracticeTransfer, PracticeTransferView>
{
    public Task<Result<PracticeTransferQuoteView>> Handle(QuotePracticeTransfer input, CancellationToken ct) => service.QuoteTransferAsync(input, ct);
    public Task<Result<PracticeTransferPage>> Handle(ListPracticeTransfers input, CancellationToken ct) => service.ListTransfersAsync(input, ct);
    public Task<Result<PracticeTransferView>> Handle(SubmitPracticeTransfer input, CancellationToken ct) => service.SubmitTransferAsync(input, ct);
    public Task<Result<PracticeTransferView>> Handle(ConfirmPracticeTransfer input, CancellationToken ct) => service.ConfirmTransferAsync(input, ct);
    public Task<Result<PracticeTransferView>> Handle(CancelPracticeTransfer input, CancellationToken ct) => service.CancelTransferAsync(input, ct);
}

public sealed partial class PracticeSubscriptionAllocationService
{
    private static PracticeTransferQuoteView TransferQuoteView(PracticeTransferQuote quote) =>
        new(quote, SubscriptionManager.MutationFingerprint(quote), quote.ValidUntilUtc);
    private static PracticeTransferView TransferView(PracticeAddOnTransfer transfer, PracticeAddOnTransferStatus? status = null) =>
        new(transfer.Id, TransferQuoteView(transfer.AcceptedQuote) with { ExpiresAtUtc = transfer.QuoteExpiresAtUtc }, Convert.ToBase64String(transfer.RowVersion),
            transfer.CreatedOnUtc, transfer.ConfirmedOnUtc, transfer.ResultAllocationId, status ?? transfer.Status, transfer.ClosedOnUtc);
    private static PracticeTransferSelection Normalize(PracticeTransferSelection selection) => selection with
    {
        ContinuedReceptionIds = selection.ContinuedReceptionIds.Order().ToArray(),
        RetainedAddOnCodes = selection.RetainedAddOnCodes.Order(StringComparer.Ordinal).ToArray()
    };

    private async Task<PracticeAddOnPeriod[]> ActiveAllocationAddOnsAsync(PracticeSubscriptionAllocation allocation, DateTime now, CancellationToken ct) =>
        (await store.AddOnPeriodsAsync(allocation.DoctorPracticeId, null, ct))
        .Where(x => x.AllocationId == allocation.Id && x.StatusAt(now) == PracticeAddOnStatus.Active)
        .OrderBy(x => x.Code, StringComparer.Ordinal).ToArray();

    private async Task<Error?> PaidFutureAllocationConflictAsync(Guid doctorId, PracticeSubscriptionAllocation source, DateTime now, CancellationToken ct)
    {
        var future = (await store.PeriodsAsync(doctorId, ct)).FirstOrDefault(p => p.SubscriptionContractId == source.SubscriptionContractId &&
            p.Status == SubscriptionStatus.Scheduled && p.StartsAtUtc > now);
        if (future is null) return null;
        var selection = await store.AllocationSelectionAsync(future.Id, ct);
        return selection?.Practices.Any(p => p.AllocationId == source.Id) != true ? null : Error.Conflict("Subscription.PaidFutureAllocationConflict",
            "A paid future subscription retains this practice allocation.", JsonSerializer.Serialize(new { SubscriptionId = future.Id, future.StartsAtUtc }, JsonSerializerOptions.Web));
    }

    public async Task<Result<PracticeTransferQuoteView>> QuoteTransferAsync(QuotePracticeTransfer input, CancellationToken ct)
    {
        var doctorId = await ActorDoctorAsync(SubscriptionPermissionNames.AllocationsManageOwn, ct);
        if (!doctorId.HasValue) return Result<PracticeTransferQuoteView>.Fail(SubscriptionErrors.Denied());
        var quote = await BuildTransferQuoteAsync(doctorId.Value, input.PracticeId, Normalize(input.Selection), clock.UtcNow, ct);
        return quote.IsSuccess ? Result<PracticeTransferQuoteView>.Ok(TransferQuoteView(quote.Value)) : Result<PracticeTransferQuoteView>.Fail(quote.Errors);
    }

    public async Task<Result<PracticeTransferPage>> ListTransfersAsync(ListPracticeTransfers input, CancellationToken ct)
    {
        var actor = input.Admin ? await subscriptions.AdminAsync(SubscriptionPermissionNames.Activate, ct) : await ActorDoctorAsync(SubscriptionPermissionNames.AllocationsManageOwn, ct);
        if (!actor.HasValue) return Result<PracticeTransferPage>.Fail(SubscriptionErrors.Denied());
        var now = clock.UtcNow;
        var views = new List<PracticeTransferView>();
        if (!input.Admin)
        {
            var (history, historyTotal) = await store.AddOnTransfersAsync(actor, null, input.Page, input.Size, ct);
            foreach (var request in history)
            {
                var stale = request.Status == PracticeAddOnTransferStatus.PendingPayment && !await TransferIsActionableAsync(request, now, ct);
                views.Add(TransferView(request, stale ? PracticeAddOnTransferStatus.Stale : null));
            }
            return Result<PracticeTransferPage>.Ok(new(views, historyTotal, input.Page, input.Size));
        }

        // Apply live pricing and eligibility before paging, so stale requests never occupy an actionable slot.
        const int batchSize = 100;
        var skip = (input.Page - 1) * input.Size;
        var total = 0;
        for (var batch = 1; ; batch++)
        {
            var (candidates, candidateTotal) = await store.AddOnTransfersAsync(null, now, batch, batchSize, ct);
            foreach (var request in candidates)
            {
                if (!await TransferIsActionableAsync(request, now, ct)) continue;
                if (total++ >= skip && views.Count < input.Size) views.Add(TransferView(request));
            }
            if (batch * batchSize >= candidateTotal) break;
        }
        return Result<PracticeTransferPage>.Ok(new(views, total, input.Page, input.Size));
    }

    private async Task<bool> TransferIsActionableAsync(PracticeAddOnTransfer transfer, DateTime now, CancellationToken ct)
    {
        if (!transfer.CanConfirmAt(now)) return false;
        var accepted = TransferQuoteView(transfer.AcceptedQuote);
        var latest = await BuildTransferQuoteAsync(transfer.DoctorId, transfer.PracticeId, accepted.Quote.Selection, now, ct);
        return latest.IsSuccess && TransferQuoteView(latest.Value).QuoteVersion == accepted.QuoteVersion;
    }

    private async Task<Result<PracticeTransferQuote>> BuildTransferQuoteAsync(Guid doctorId, Guid practiceId,
        PracticeTransferSelection selection, DateTime now, CancellationToken ct)
    {
        var doctor = await data.FindDoctorByIdAsync(doctorId, ct);
        var account = doctor is null ? null : await data.FindUserByIdAsync(doctor.ApplicationUserId, ct);
        if (doctor?.ApprovalStatus != DoctorApprovalStatus.Approved || account is not { IsActive: true, IsFirstLogin: false })
            return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Denied("DoctorNotApproved"));
        if ((await data.FindDoctorPracticeAsync(practiceId, ct))?.DoctorId != doctorId)
            return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.NotFound);
        var source = await store.AllocationAsync(practiceId, ct);
        if (source is null || source.SubscriptionContractId == selection.TargetContractId)
            return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Conflict("AllocationConflict"));
        var row = RowVersionCodec.Decode(selection.AllocationVersion);
        if (row is null || !source.RowVersion.AsSpan().SequenceEqual(row))
            return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Conflict("StaleRowVersion"));
        var future = await PaidFutureAllocationConflictAsync(doctorId, source, now, ct);
        if (future is not null) return Result<PracticeTransferQuote>.Fail(future);
        var target = await ValidateTargetCapacityAsync(doctorId, selection.TargetContractId, now, ct);
        if (target.IsFailure) return Result<PracticeTransferQuote>.Fail(target.Errors);
        var assignments = await store.AssignmentsAsync(practiceId, ct);
        var continued = (await store.ActiveReceptionIdsAsync(selection.TargetContractId, practiceId, ct)).ToHashSet();
        foreach (var id in selection.ContinuedReceptionIds)
        {
            var reception = await data.FindDoctorReceptionAsync(id, ct);
            if (!assignments.Any(a => a.ReceptionId == id && a.IsActive) || reception?.Reception.OwnerDoctorId != doctorId || !reception.User.IsActive)
                return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Invalid("ReceptionSelectionInvalid"));
            continued.Add(id);
        }
        if (continued.Count > target.Value.ReceptionLimit)
            return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Conflict("ReceptionCapacityReached"));
        var sourcePeriod = await store.EffectivePracticePeriodAsync(doctorId, practiceId, now, ct);
        var active = (await ActiveAllocationAddOnsAsync(source, now, ct)).Where(a => a.SubscriptionId == sourcePeriod?.Id).ToArray();
        if (selection.RetainedAddOnCodes.Any(code => !active.Any(a => a.Code == code)))
            return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Invalid("InvalidAddOnSelection"));
        var previousCredits = await store.AddOnCreditsAsync(active.Select(a => a.Id).ToArray(), ct);
        if (previousCredits.Count > 0) return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Conflict("AddOnCreditConsumed"));
        var period = target.Value;
        var targetTerms = period.Terms;
        var eligibleTarget = period.SubscriptionKind == SubscriptionKind.Paid && targetTerms.ProductCode == "FULL_PLATFORM";
        var targetFeatures = targetTerms.Features.Where(f => f.AccessLevel == FeatureAccessLevel.Full).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        if (eligibleTarget)
            targetFeatures.UnionWith(PracticeAddOnCatalog.All.Where(m => selection.RetainedAddOnCodes.Contains(m.Code)).SelectMany(m => m.FeatureCodes));
        var catalog = active.Length == 0 ? null : await store.CatalogAsync(ct);
        var settings = options.CurrentValue;
        var definitions = PracticeAddOnCatalog.Read(settings);
        var lines = new List<PracticeTransferAddOnLine>(active.Length);
        var expires = period.EndsAtUtc!.Value;
        if (sourcePeriod?.EndsAtUtc is { } sourceEnd && sourceEnd < expires) expires = sourceEnd;
        foreach (var addOn in active)
        {
            var definition = definitions.Single(m => m.Code == addOn.Code);
            var unusedDays = Math.Min(addOn.PurchasedDays, PracticeAddOnPricing.BillableDays(now, addOn.EndsAtUtc));
            var creditBoundary = addOn.EndsAtUtc.AddDays(1 - unusedDays);
            if (creditBoundary < expires) expires = creditBoundary;
            var unused = PracticeAddOnPricing.UnusedValue(addOn.EffectivePaidAmount, addOn.PurchasedDays, addOn.EndsAtUtc, now);
            var included = definition.Included(targetTerms.Features);
            PracticeAddOnTerms? replacement = null;
            decimal applied = 0;
            if (!included && eligibleTarget && selection.RetainedAddOnCodes.Contains(addOn.Code))
            {
                if (definition.RequiredFeature is not null && !targetFeatures.Contains(definition.RequiredFeature))
                    return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Invalid("AddOnDependencyMissing"));
                replacement = PracticeAddOnCatalog.Terms(definition, settings, catalog!.Features, period.BillingCycle!.Value,
                    period.StartsAtUtc!.Value, period.EndsAtUtc!.Value, now);
                if (replacement is null || replacement.Currency != period.Currency)
                    return Result<PracticeTransferQuote>.Fail(SubscriptionErrors.Conflict("AddOnCatalogUnavailable"));
                applied = Math.Min(replacement.AcceptedAmount, PracticeAddOnPricing.Round(unused));
                var priceBoundary = period.EndsAtUtc.Value.AddDays(1 - PracticeAddOnPricing.BillableDays(now, period.EndsAtUtc.Value));
                if (priceBoundary < expires) expires = priceBoundary;
            }
            lines.Add(new(addOn.Id, addOn.Code, included ? "Included" : replacement is null ? "Ended" : "Replaced",
                addOn.EffectivePaidAmount, unusedDays, unused, applied, (replacement?.AcceptedAmount ?? 0) - applied, replacement));
        }
        var lost = (await store.ReadWindowsAsync(doctorId, now, ct)).Where(w => w.Current && w.PracticeId == practiceId &&
            w.AccessLevel == FeatureAccessLevel.Full && !targetFeatures.Contains(w.FeatureCode)).Select(w => w.FeatureCode).Distinct().Order(StringComparer.Ordinal).ToArray();
        var eligibleReplacements = eligibleTarget ? definitions.Where(m => m.Enabled && !m.Included(targetTerms.Features) &&
            active.Any(a => a.Code == m.Code)).Select(m => m.Code).ToArray() : [];
        return Result<PracticeTransferQuote>.Ok(new(doctorId, practiceId, source.Id, sourcePeriod?.Id, period.Id,
            Convert.ToBase64String(period.RowVersion), period.EndsAtUtc!.Value, selection, lines, lost, targetTerms.PlanCode, targetTerms.BillingCycle,
            period.ReceptionLimit, assignments.Where(a => a.IsActive).Select(a => a.ReceptionId).Order().ToArray(),
            definitions.Where(m => m.Included(targetTerms.Features)).Select(m => m.Code).ToArray(), eligibleReplacements) { ValidUntilUtc = expires });
    }

    public async Task<Result<PracticeTransferView>> SubmitTransferAsync(SubmitPracticeTransfer input, CancellationToken ct)
    {
        var doctorId = await ActorDoctorAsync(SubscriptionPermissionNames.AllocationsManageOwn, ct);
        if (!doctorId.HasValue) return Result<PracticeTransferView>.Fail(SubscriptionErrors.Denied());
        var actor = current.UserId!.Value;
        await store.AcquireSubscriptionCapacityLockAsync(doctorId.Value, ct);
        var key = input.Key.Trim();
        var selection = Normalize(input.Selection);
        var fingerprint = input.Replaces is null
            ? SubscriptionManager.MutationFingerprint(new { Operation = "AddOnTransferSubmit", actor, input.PracticeId, selection, input.QuoteVersion })
            : SubscriptionManager.MutationFingerprint(new { Operation = "AddOnTransferReplace", actor, input.PracticeId, selection, input.QuoteVersion, input.Replaces });
        var replay = await ReplayTransferAsync(actor, key, fingerprint, ct);
        if (replay is not null) return replay;
        var now = clock.UtcNow;
        await store.ApplyDueSelectionsAsync(doctorId.Value, now, actor, ct);
        var currentQuote = await BuildTransferQuoteAsync(doctorId.Value, input.PracticeId, selection, now, ct);
        if (currentQuote.IsFailure) return Result<PracticeTransferView>.Fail(currentQuote.Errors);
        var quote = TransferQuoteView(currentQuote.Value);
        if (quote.QuoteVersion != input.QuoteVersion)
            return Result<PracticeTransferView>.Fail(SubscriptionManager.AddOnLifecycleQuoteChanged(quote.QuoteVersion, quote.Quote.AmountPayable));
        var transfer = new PracticeAddOnTransfer(currentQuote.Value, actor, now);
        var pending = await store.PendingAddOnTransferAsync(input.PracticeId, ct);
        if (input.Replaces is { } replacement)
        {
            if (pending is null || pending.Id != replacement.RequestId)
                return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("AddOnRequestAlreadyProcessed"));
            if (!TransferRowMatches(pending, replacement.RowVersion))
                return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("StaleRowVersion"));
            await CloseTransferAsync(pending, actor, now, transfer.Id, ct);
            await store.SaveChangesAsync(ct); // Release the pending slot inside the same transaction as the replacement.
        }
        else if (pending is not null)
            return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("AddOnTransferAlreadyPending"));
        store.Add(transfer);
        if (currentQuote.Value.AmountPayable == 0)
        {
            var moved = await CompleteTransferAsync(transfer, currentQuote.Value, actor, key, null, null, now, ct);
            if (moved.IsFailure) return Result<PracticeTransferView>.Fail(moved.Errors);
        }
        else
        {
            var period = (await store.FindAsync(transfer.TargetPeriodId, ct))!;
            lifecycle.History(period, "AddOnTransferRequested", period.Status, actor, null,
                $"transfer-requested:{transfer.Id}", metadata: new { transfer.Id, transfer.PracticeId }, eventAtUtc: now);
        }
        return await SaveTransferAsync(transfer, actor, key, fingerprint, now, ct);
    }

    public async Task<Result<PracticeTransferView>> CancelTransferAsync(CancelPracticeTransfer input, CancellationToken ct)
    {
        var doctor = await ActorDoctorAsync(SubscriptionPermissionNames.AllocationsManageOwn, ct);
        if (!doctor.HasValue) return Result<PracticeTransferView>.Fail(SubscriptionErrors.Denied());
        if (await store.TransferDoctorIdAsync(input.RequestId, ct) != doctor)
            return Result<PracticeTransferView>.Fail(SubscriptionErrors.NotFound);
        var actor = current.UserId!.Value;
        await store.AcquireSubscriptionCapacityLockAsync(doctor.Value, ct);
        var key = input.Key.Trim();
        var fingerprint = SubscriptionManager.MutationFingerprint(new { Operation = "AddOnTransferCancel", actor, Input = input with { Key = key } });
        var replay = await ReplayTransferAsync(actor, key, fingerprint, ct);
        if (replay is not null) return replay;
        var transfer = (await store.AddOnTransferAsync(input.RequestId, ct))!;
        if (transfer.Status != PracticeAddOnTransferStatus.PendingPayment)
            return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("AddOnRequestAlreadyProcessed"));
        if (!TransferRowMatches(transfer, input.RowVersion))
            return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("StaleRowVersion"));
        var now = clock.UtcNow;
        await CloseTransferAsync(transfer, actor, now, null, ct);
        return await SaveTransferAsync(transfer, actor, key, fingerprint, now, ct);
    }

    private static bool TransferRowMatches(PracticeAddOnTransfer transfer, string value) =>
        RowVersionCodec.Decode(value) is { } row && transfer.RowVersion.AsSpan().SequenceEqual(row);

    private async Task CloseTransferAsync(PracticeAddOnTransfer transfer, Guid actor, DateTime now, Guid? replacementId, CancellationToken ct)
    {
        transfer.Close(actor, now, replacementId.HasValue);
        var target = (await store.FindAsync(transfer.TargetPeriodId, ct))!;
        lifecycle.History(target, replacementId.HasValue ? "AddOnTransferSuperseded" : "AddOnTransferCancelled", target.Status, actor, null,
            $"transfer-closed:{transfer.Id}", metadata: new { transfer.Id, transfer.PracticeId, ReplacementRequestId = replacementId }, eventAtUtc: now);
    }

    public async Task<Result<PracticeTransferView>> ConfirmTransferAsync(ConfirmPracticeTransfer input, CancellationToken ct)
    {
        var actor = await subscriptions.AdminAsync(SubscriptionPermissionNames.Activate, ct);
        if (!actor.HasValue) return Result<PracticeTransferView>.Fail(SubscriptionErrors.Denied());
        var owner = await store.TransferDoctorIdAsync(input.RequestId, ct);
        if (!owner.HasValue) return Result<PracticeTransferView>.Fail(SubscriptionErrors.NotFound);
        await store.AcquireSubscriptionCapacityLockAsync(owner.Value, ct);
        var key = input.Key.Trim();
        var fingerprint = SubscriptionManager.MutationFingerprint(new { Operation = "AddOnTransferConfirm", actor, Input = input with { Key = key } });
        var replay = await ReplayTransferAsync(actor.Value, key, fingerprint, ct);
        if (replay is not null) return replay;
        var transfer = (await store.AddOnTransferAsync(input.RequestId, ct))!;
        if (transfer.Status != PracticeAddOnTransferStatus.PendingPayment)
            return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("AddOnRequestAlreadyProcessed"));
        if (!TransferRowMatches(transfer, input.RowVersion))
            return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("StaleRowVersion"));
        var now = clock.UtcNow;
        if (!transfer.CanConfirmAt(now)) return Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("AddOnTransferQuoteExpired"));
        await store.ApplyDueSelectionsAsync(owner.Value, now, actor.Value, ct);
        var accepted = TransferQuoteView(transfer.AcceptedQuote);
        var latest = await BuildTransferQuoteAsync(owner.Value, transfer.PracticeId, accepted.Quote.Selection, now, ct);
        if (latest.IsFailure) return Result<PracticeTransferView>.Fail(latest.Errors);
        var quote = TransferQuoteView(latest.Value);
        if (input.QuoteVersion != quote.QuoteVersion || accepted.QuoteVersion != quote.QuoteVersion)
            return Result<PracticeTransferView>.Fail(SubscriptionManager.AddOnLifecycleQuoteChanged(quote.QuoteVersion, quote.Quote.AmountPayable));
        if (input.AmountReceived != latest.Value.AmountPayable)
            return Result<PracticeTransferView>.Fail(SubscriptionErrors.Invalid("PaymentAmountMismatch"));
        var completed = await CompleteTransferAsync(transfer, latest.Value, actor.Value, key, input.PaidAtUtc, input.Reference, now, ct);
        return completed.IsFailure ? Result<PracticeTransferView>.Fail(completed.Errors) : await SaveTransferAsync(transfer, actor.Value, key, fingerprint, now, ct);
    }

    private async Task<Result> CompleteTransferAsync(PracticeAddOnTransfer transfer, PracticeTransferQuote quote, Guid actor,
        string key, DateTime? paidAtUtc, string? reference, DateTime now, CancellationToken ct)
    {
        var source = (await store.AllocationAsync(quote.PracticeId, ct))!;
        var target = (await store.FindAsync(quote.TargetPeriodId, ct))!;
        SubscriptionPayment? payment = null;
        if (quote.AmountPayable > 0 || quote.AppliedCredit > 0)
        {
            if (!options.CurrentValue.PaymentMethods.Cash) return Result.Fail(SubscriptionErrors.Invalid("PaymentMethodDisabled"));
            if (paidAtUtc is { } paid && (paid.Kind != DateTimeKind.Utc || paid > now)) return Result.Fail(SubscriptionErrors.Invalid("InvalidPaymentTimestamp"));
            if (await store.PaymentByKeyAsync(key, ct) is not null) return Result.Fail(SubscriptionErrors.Conflict("PaymentAlreadyRecorded"));
            payment = new SubscriptionPayment(Guid.NewGuid(), target.Id, SubscriptionPaymentType.AddOnTransfer, SubscriptionPaymentMethod.Cash,
                quote.AmountPayable, target.Currency, paidAtUtc ?? now, actor, reference, null, key, now);
            store.Add(payment);
        }
        var release = source.Release(now, actor, "Practice transfer");
        if (release.IsFailure) return release;
        var addOns = (await ActiveAllocationAddOnsAsync(source, now, ct)).ToDictionary(a => a.Id);
        foreach (var line in quote.AddOns) addOns[line.SourceAddOnId].Supersede(now);
        await store.SaveChangesAsync(ct); // Close the previous allocation and commercial coverage inside the enclosing transaction.
        var allocation = new PracticeSubscriptionAllocation(quote.PracticeId, target.SubscriptionContractId, now, actor);
        store.Add(allocation);
        var lines = new List<SubscriptionPaymentBreakdown>();
        foreach (var line in quote.AddOns)
        {
            var addOn = addOns[line.SourceAddOnId];
            PracticeAddOnPeriod? replacement = null;
            if (line.Replacement is { } terms)
            {
                replacement = new(target, allocation, terms, now, now, line.CashPayable, line.AppliedCredit, payment?.Id);
                store.Add(replacement);
                lines.Add(new(replacement.Code, line.CashPayable, line.AppliedCredit, replacement.Id));
            }
            store.Add(new PracticeAddOnCredit(addOn, transfer.Id, PracticeAddOnDisposition.Transfer,
                line.CalculatedCredit, line.AppliedCredit, now, replacement?.Id, payment?.Id));
        }
        if (payment is not null)
        {
            payment.RecordBreakdown(lines);
            foreach (var line in payment.Lines) store.Add(line);
        }
        foreach (var assignment in (await store.AssignmentsAsync(quote.PracticeId, ct))
            .Where(a => a.IsActive && !quote.Selection.ContinuedReceptionIds.Contains(a.ReceptionId)))
            assignment.Deactivate(actor);
        transfer.Confirm(actor, allocation.Id, now);
        if (quote.SourcePeriodId is { } sourceId && await store.FindAsync(sourceId, ct) is { } sourcePeriod)
            lifecycle.History(sourcePeriod, "PracticeAllocationReleased", sourcePeriod.Status, actor, "Practice transfer", $"transfer-source:{transfer.Id}",
                metadata: new { transfer.Id, quote.PracticeId, SourceAllocationId = source.Id }, eventAtUtc: now);
        lifecycle.History(target, "AddOnTransferConfirmed", target.Status, actor, null, $"transfer-confirmed:{transfer.Id}",
            metadata: new { transfer.Id, quote.PracticeId, AllocationId = allocation.Id, quote.AmountPayable, quote.AppliedCredit }, eventAtUtc: now);
        await projections.QueueAsync(new($"commercial-transfer:{transfer.Id}", quote.PracticeId, quote.DoctorId, true, true), ct);
        return Result.Ok();
    }

    private async Task<Result<PracticeTransferView>?> ReplayTransferAsync(Guid actor, string key, string fingerprint, CancellationToken ct)
    {
        var receipt = await store.ReceiptAsync(key, ct);
        if (receipt is null)
            return await store.PaymentByKeyAsync(key, ct) is null ? null
                : Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("IdempotencyConflict"));
        return receipt.ActorId == actor && receipt.Fingerprint == fingerprint && await store.AddOnTransferAsync(receipt.ResultId, ct) is { } transfer
            ? Result<PracticeTransferView>.Ok(TransferView(transfer)) : Result<PracticeTransferView>.Fail(SubscriptionErrors.Conflict("IdempotencyConflict"));
    }

    private async Task<Result<PracticeTransferView>> SaveTransferAsync(PracticeAddOnTransfer transfer, Guid actor,
        string key, string fingerprint, DateTime now, CancellationToken ct)
    {
        store.Add(new SubscriptionMutationReceipt(key, actor, fingerprint, transfer.Id, now));
        await store.SaveChangesAsync(ct);
        return Result<PracticeTransferView>.Ok(TransferView(transfer));
    }
}

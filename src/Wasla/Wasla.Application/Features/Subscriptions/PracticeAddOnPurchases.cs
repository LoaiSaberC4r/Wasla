using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Persistence;
using BuildingBlock.Domain.Results;
using FluentValidation;
using Wasla.Application.Features.Doctors;
using Wasla.Application.Persistence;
using Wasla.Domain.Common;
using Wasla.Domain.Subscriptions;

namespace Wasla.Application.Features.Subscriptions;

public sealed record PracticeAddOnQuoteView(PracticeAddOnQuote Quote, string QuoteVersion);
public sealed record PracticeAddOnRequestView(Guid Id, PracticeAddOnRequestStatus Status, PracticeAddOnQuoteView Submitted,
    PracticeAddOnQuoteView Accepted, PracticeAddOnQuoteView? Confirmed, string RowVersion, DateTime CreatedOnUtc,
    DateTime? ReviewedOnUtc, string? Reason);
public sealed record PracticeAddOnRequestPage(IReadOnlyList<PracticeAddOnRequestView> Items, int Total, int Page, int Size);
public sealed record PracticeAddOnPeriodView(Guid Id, string Code, PracticeAddOnStatus Status, Guid AllocationId, Guid SubscriptionId,
    DateTime StartsAtUtc, DateTime EndsAtUtc, DateTime? SupersededAtUtc, decimal FullPeriodPrice, decimal CashPaidAmount,
    decimal AppliedCreditAmount, decimal EffectivePaidAmount, string Currency, Guid? PurchaseRequestId);
public sealed record PracticeAddOnState(PracticeAddOnDefinition Module, string State);
public sealed record PracticeAddOnOverview(Guid PracticeId, Guid? SubscriptionId, Guid? AllocationId,
    IReadOnlyList<PracticeAddOnState> Modules, IReadOnlyList<PracticeAddOnPeriodView> Periods, IReadOnlyList<SubscriptionReadWindow> Features);

public sealed record PracticeAddOnsQuery(Guid PracticeId) : IQuery<PracticeAddOnOverview>;
public sealed record PracticeAddOnQuoteQuery(Guid PracticeId, IReadOnlyList<string> Codes) : IQuery<PracticeAddOnQuoteView>;
public sealed record PracticeAddOnConfirmationQuoteQuery(Guid RequestId, bool Admin) : IQuery<PracticeAddOnQuoteView>;
public sealed record PracticeAddOnRequestsQuery(bool Admin, PracticeAddOnRequestStatus? Status, int Page = 1, int Size = 20) : IQuery<PracticeAddOnRequestPage>;
public sealed record CreatePracticeAddOnRequest(Guid PracticeId, IReadOnlyList<string> Codes, string QuoteVersion, string Key)
    : ICommand<PracticeAddOnRequestView>, ITransactionalCommand<WaslaWritePersistence>;
public enum PracticeAddOnReview { Cancel = 1, Reject = 2, Confirm = 3, AcceptRevision = 4 }
public sealed record ReviewPracticeAddOnRequest(Guid RequestId, PracticeAddOnReview Operation, string RowVersion, string Key,
    string? QuoteVersion = null, decimal? AmountReceived = null, DateTime? PaidAtUtc = null, string? Reference = null,
    string? Reason = null) : ICommand<PracticeAddOnRequestView>, ITransactionalCommand<WaslaWritePersistence>;

internal sealed class PracticeAddOnQuoteQueryValidator : AbstractValidator<PracticeAddOnQuoteQuery>
{
    public PracticeAddOnQuoteQueryValidator()
    {
        RuleFor(x => x.PracticeId).NotEmpty();
        RuleFor(x => x.Codes).NotNull().Must(x => x is { Count: >= 1 and <= 6 });
        RuleForEach(x => x.Codes).NotEmpty().MaximumLength(100);
    }
}

internal sealed class CreatePracticeAddOnRequestValidator : AbstractValidator<CreatePracticeAddOnRequest>
{
    public CreatePracticeAddOnRequestValidator()
    {
        RuleFor(x => x.PracticeId).NotEmpty();
        RuleFor(x => x.Codes).NotNull().Must(x => x is { Count: >= 1 and <= 6 });
        RuleForEach(x => x.Codes).NotEmpty().MaximumLength(100);
        RuleFor(x => x.QuoteVersion).NotEmpty().Length(64);
        RuleFor(x => x.Key).NotEmpty().MaximumLength(150);
    }
}

internal sealed class ReviewPracticeAddOnRequestValidator : AbstractValidator<ReviewPracticeAddOnRequest>
{
    public ReviewPracticeAddOnRequestValidator()
    {
        RuleFor(x => x.RequestId).NotEmpty();
        RuleFor(x => x.Operation).IsInEnum();
        RuleFor(x => x.RowVersion).Must(RowVersionCodec.IsValid);
        RuleFor(x => x.Key).NotEmpty().MaximumLength(150);
        RuleFor(x => x.QuoteVersion).NotEmpty().Length(64).When(x => x.Operation is PracticeAddOnReview.Confirm or PracticeAddOnReview.AcceptRevision);
        RuleFor(x => x.AmountReceived).NotNull().GreaterThanOrEqualTo(0).When(x => x.Operation == PracticeAddOnReview.Confirm);
        RuleFor(x => x.Reason).NotEmpty().When(x => x.Operation == PracticeAddOnReview.Reject);
        RuleFor(x => x.Reason).MaximumLength(2000);
        RuleFor(x => x.Reference).MaximumLength(200);
    }
}

internal sealed class PracticeAddOnRequestsQueryValidator : AbstractValidator<PracticeAddOnRequestsQuery>
{
    public PracticeAddOnRequestsQueryValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, 1_000_000);
        RuleFor(x => x.Size).InclusiveBetween(1, 100);
        RuleFor(x => x.Status).IsInEnum().When(x => x.Status.HasValue);
    }
}

internal sealed class PracticeAddOnHandlers(SubscriptionManager manager) :
    IQueryHandler<PracticeAddOnsQuery, PracticeAddOnOverview>, IQueryHandler<PracticeAddOnQuoteQuery, PracticeAddOnQuoteView>,
    IQueryHandler<PracticeAddOnConfirmationQuoteQuery, PracticeAddOnQuoteView>, IQueryHandler<PracticeAddOnRequestsQuery, PracticeAddOnRequestPage>,
    ICommandHandler<CreatePracticeAddOnRequest, PracticeAddOnRequestView>, ICommandHandler<ReviewPracticeAddOnRequest, PracticeAddOnRequestView>
{
    public Task<Result<PracticeAddOnOverview>> Handle(PracticeAddOnsQuery request, CancellationToken ct) => manager.ReadAddOnsAsync(request.PracticeId, ct);
    public Task<Result<PracticeAddOnQuoteView>> Handle(PracticeAddOnQuoteQuery request, CancellationToken ct) => manager.QuoteAddOnsAsync(request, ct);
    public Task<Result<PracticeAddOnQuoteView>> Handle(PracticeAddOnConfirmationQuoteQuery request, CancellationToken ct) => manager.ConfirmationQuoteAsync(request, ct);
    public Task<Result<PracticeAddOnRequestPage>> Handle(PracticeAddOnRequestsQuery request, CancellationToken ct) => manager.ListAddOnRequestsAsync(request, ct);
    public Task<Result<PracticeAddOnRequestView>> Handle(CreatePracticeAddOnRequest request, CancellationToken ct) => manager.SubmitAddOnRequestAsync(request, ct);
    public Task<Result<PracticeAddOnRequestView>> Handle(ReviewPracticeAddOnRequest request, CancellationToken ct) => manager.ReviewAddOnRequestAsync(request, ct);
}

public sealed partial class SubscriptionManager
{
    private static PracticeAddOnQuoteView QuoteView(PracticeAddOnQuote quote) => new(quote, MutationFingerprint(quote));
    private static PracticeAddOnRequestView RequestView(PracticeAddOnRequest request) => new(request.Id, request.Status,
        QuoteView(request.SubmittedQuote), QuoteView(request.AcceptedQuote), request.ConfirmedQuote is { } confirmed ? QuoteView(confirmed) : null,
        Convert.ToBase64String(request.RowVersion), request.CreatedOnUtc, request.ReviewedOnUtc, request.Reason);
    private static Error AddOnQuoteChanged(PracticeAddOnQuoteView quote) => AddOnLifecycleQuoteChanged(quote.QuoteVersion, quote.Quote.AmountPayable);
    private static PracticeAddOnPeriodView AddOnPeriodView(PracticeAddOnPeriod p, DateTime now) => new(p.Id, p.Code, p.StatusAt(now),
        p.AllocationId, p.SubscriptionId, p.StartsAtUtc, p.EndsAtUtc, p.SupersededAtUtc, p.FullPeriodPrice, p.CashPaidAmount,
        p.AppliedCreditAmount, p.EffectivePaidAmount, p.Currency, p.PurchaseRequestId);

    public async Task<Result<PracticeAddOnOverview>> ReadAddOnsAsync(Guid practiceId, CancellationToken ct)
    {
        var doctorId = await OwnDoctorAsync(SubscriptionPermissionNames.ViewOwn, ct);
        if (!doctorId.HasValue) return Result<PracticeAddOnOverview>.Fail(SubscriptionErrors.Denied());
        if ((await doctors.FindDoctorPracticeAsync(practiceId, ct))?.DoctorId != doctorId)
            return Result<PracticeAddOnOverview>.Fail(SubscriptionErrors.NotFound);
        var now = clock.UtcNow;
        var period = await store.EffectivePracticePeriodAsync(doctorId.Value, practiceId, now, ct);
        var allocation = await store.AllocationAsync(practiceId, ct);
        var features = (await store.ReadWindowsAsync(doctorId.Value, now, ct)).Where(w => w.PracticeId == practiceId).ToArray();
        var history = await store.AddOnPeriodsAsync(practiceId, null, ct);
        var (pending, _) = await store.AddOnRequestsAsync(doctorId, practiceId, PracticeAddOnRequestStatus.PendingPayment, 1, 100, ct);
        var modules = PracticeAddOnCatalog.Read(options.CurrentValue).Select(m =>
        {
            var current = history.Any(p => p.Code == m.Code && p.SubscriptionId == period?.Id && p.AllocationId == allocation?.Id && p.StatusAt(now) == PracticeAddOnStatus.Active);
            var hasDependency = m.RequiredFeature is null || features.Any(f => f.Current && f.FeatureCode == m.RequiredFeature && f.AccessLevel == FeatureAccessLevel.Full);
            var state = m.Included(period?.Terms.Features ?? []) ? "Included" :
                current ? hasDependency ? "Active" : "UnavailableDependency" :
                pending.Any(p => p.SubscriptionId == period?.Id && p.AllocationId == allocation?.Id && p.SubmittedQuote.Modules.Any(x => x.Code == m.Code)) ? "Pending" :
                !EligibleAddOnPeriod(period) || !m.Enabled ? "Unavailable" : !hasDependency ? "UnavailableDependency" : "Available";
            return new PracticeAddOnState(m, state);
        }).ToArray();
        return Result<PracticeAddOnOverview>.Ok(new(practiceId, period?.Id, allocation?.Id, modules,
            history.Select(p => AddOnPeriodView(p, now)).ToArray(), features));
    }

    public async Task<Result<PracticeAddOnQuoteView>> QuoteAddOnsAsync(PracticeAddOnQuoteQuery request, CancellationToken ct)
    {
        var doctorId = await OwnDoctorAsync(SubscriptionPermissionNames.RequestChangeOwn, ct);
        return doctorId.HasValue ? await BuildAddOnQuoteAsync(doctorId.Value, request.PracticeId, request.Codes, clock.UtcNow, null, ct)
            : Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Denied());
    }

    private static bool EligibleAddOnPeriod(DoctorSubscription? period) =>
        period?.SubscriptionKind == SubscriptionKind.Paid && period.Terms.ProductCode == "FULL_PLATFORM" && period.BillingCycle.HasValue;

    private async Task<Result<PracticeAddOnQuoteView>> BuildAddOnQuoteAsync(Guid doctorId, Guid practiceId, IReadOnlyList<string> codes,
        DateTime now, PracticeAddOnRequest? existing, CancellationToken ct)
    {
        var doctor = await doctors.FindDoctorByIdAsync(doctorId, ct);
        var account = doctor is null ? null : await doctors.FindUserByIdAsync(doctor.ApplicationUserId, ct);
        if (doctor?.ApprovalStatus != DoctorApprovalStatus.Approved || account is not { IsActive: true, IsFirstLogin: false })
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Denied("DoctorNotApproved"));
        if ((await doctors.FindDoctorPracticeAsync(practiceId, ct))?.DoctorId != doctorId)
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.NotFound);
        var allocation = await store.AllocationAsync(practiceId, ct);
        var period = await store.EffectivePracticePeriodAsync(doctorId, practiceId, now, ct);
        if (existing is not null && (existing.AllocationId != allocation?.Id || existing.SubscriptionId != period?.Id))
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Conflict("AddOnScopeChanged"));
        if (allocation is null || !EligibleAddOnPeriod(period))
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Invalid("AddOnIneligiblePeriod"));

        var settings = options.CurrentValue;
        var selected = PracticeAddOnCatalog.Read(settings).Where(d => codes.Contains(d.Code, StringComparer.Ordinal)).ToArray();
        if (selected.Length != codes.Count || selected.Length == 0)
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Invalid("InvalidAddOnSelection"));
        var baseFeatures = period!.Terms.Features;
        if (selected.Any(d => d.Included(baseFeatures)))
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Conflict("AddOnAlreadyIncluded"));
        var active = (await store.AddOnPeriodsAsync(practiceId, period.Id, ct)).Where(p => p.AllocationId == allocation.Id && p.StatusAt(now) == PracticeAddOnStatus.Active).ToArray();
        if (selected.Any(d => active.Any(p => p.Code == d.Code)))
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Conflict("AddOnAlreadyActive"));
        var (pending, _) = await store.AddOnRequestsAsync(doctorId, practiceId, PracticeAddOnRequestStatus.PendingPayment, 1, 100, ct);
        if (pending.Any(p => p.Id != existing?.Id && p.AllocationId == allocation.Id && p.SubscriptionId == period.Id &&
            p.SubmittedQuote.Modules.Any(m => codes.Contains(m.Code))))
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Conflict("AddOnAlreadyPending"));
        var granted = baseFeatures.Where(f => f.AccessLevel == FeatureAccessLevel.Full).Select(f => f.Code)
            .Concat(active.SelectMany(p => p.Features.Where(f => f.AccessLevel == FeatureAccessLevel.Full).Select(f => f.Code)))
            .Concat(selected.SelectMany(d => d.FeatureCodes)).ToHashSet(StringComparer.Ordinal);
        if (selected.Any(d => d.RequiredFeature is not null && !granted.Contains(d.RequiredFeature)))
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Invalid("AddOnDependencyMissing"));

        var catalog = await store.CatalogAsync(ct);
        var start = period.StartsAtUtc!.Value;
        var end = period.EndsAtUtc!.Value;
        var terms = selected.Select(d => PracticeAddOnCatalog.Terms(d, settings, catalog.Features, period.BillingCycle!.Value, start, end, now)).ToArray();
        if (terms.Any(t => t is null) || settings.Currency != period.Currency)
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Conflict("AddOnCatalogUnavailable"));
        return Result<PracticeAddOnQuoteView>.Ok(QuoteView(new(doctorId, practiceId, allocation.Id, period.Id,
            Convert.ToBase64String(allocation.RowVersion), Convert.ToBase64String(period.RowVersion), end,
            PracticeAddOnPricing.BillableDays(now, end), terms.Select(t => t!).ToArray())));
    }

    public async Task<Result<PracticeAddOnRequestPage>> ListAddOnRequestsAsync(PracticeAddOnRequestsQuery query, CancellationToken ct)
    {
        var actor = query.Admin ? await AdminAsync(SubscriptionPermissionNames.ViewAll, ct) : await OwnDoctorAsync(SubscriptionPermissionNames.ViewOwn, ct);
        if (!actor.HasValue) return Result<PracticeAddOnRequestPage>.Fail(SubscriptionErrors.Denied());
        var (items, total) = await store.AddOnRequestsAsync(query.Admin ? null : actor, null, query.Status, query.Page, query.Size, ct);
        return Result<PracticeAddOnRequestPage>.Ok(new(items.Select(RequestView).ToArray(), total, query.Page, query.Size));
    }

    public async Task<Result<PracticeAddOnQuoteView>> ConfirmationQuoteAsync(PracticeAddOnConfirmationQuoteQuery query, CancellationToken ct)
    {
        var actor = query.Admin ? await AdminAsync(SubscriptionPermissionNames.Activate, ct) : await OwnDoctorAsync(SubscriptionPermissionNames.RequestChangeOwn, ct);
        if (!actor.HasValue) return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Denied());
        var request = await store.AddOnRequestAsync(query.RequestId, ct);
        if (request is null || !query.Admin && request.DoctorId != actor)
            return Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.NotFound);
        return await CurrentAddOnQuoteAsync(request, clock.UtcNow, ct);
    }

    private Task<Result<PracticeAddOnQuoteView>> CurrentAddOnQuoteAsync(PracticeAddOnRequest request, DateTime now, CancellationToken ct) =>
        request.Status == PracticeAddOnRequestStatus.PendingPayment
            ? BuildAddOnQuoteAsync(request.DoctorId, request.PracticeId, request.SubmittedQuote.Modules.Select(m => m.Code).ToArray(), now, request, ct)
            : Task.FromResult(Result<PracticeAddOnQuoteView>.Fail(SubscriptionErrors.Conflict("AddOnRequestAlreadyProcessed")));

    public async Task<Result<PracticeAddOnRequestView>> SubmitAddOnRequestAsync(CreatePracticeAddOnRequest command, CancellationToken ct)
    {
        var doctorId = await OwnDoctorAsync(SubscriptionPermissionNames.RequestChangeOwn, ct);
        if (!doctorId.HasValue) return Result<PracticeAddOnRequestView>.Fail(SubscriptionErrors.Denied());
        var actor = currentUser.UserId!.Value;
        await store.AcquireSubscriptionCapacityLockAsync(doctorId.Value, ct);
        var key = command.Key.Trim();
        var fingerprint = MutationFingerprint(new { Operation = "AddOnSubmit", actor, command.PracticeId, Codes = command.Codes.Order(StringComparer.Ordinal), command.QuoteVersion });
        var replay = await ReplayAddOnAsync(key, fingerprint, actor, ct);
        if (replay is not null) return replay;
        var now = clock.UtcNow;
        var quote = await BuildAddOnQuoteAsync(doctorId.Value, command.PracticeId, command.Codes, now, null, ct);
        if (quote.IsFailure) return Result<PracticeAddOnRequestView>.Fail(quote.Errors);
        if (quote.Value.QuoteVersion != command.QuoteVersion) return Result<PracticeAddOnRequestView>.Fail(AddOnQuoteChanged(quote.Value));
        var request = new PracticeAddOnRequest(quote.Value.Quote, actor, now);
        store.Add(request);
        return await SaveAddOnRequestAsync(request, key, fingerprint, actor, now, "AddOnRequested", ct);
    }

    public async Task<Result<PracticeAddOnRequestView>> ReviewAddOnRequestAsync(ReviewPracticeAddOnRequest command, CancellationToken ct)
    {
        var admin = command.Operation is PracticeAddOnReview.Confirm or PracticeAddOnReview.Reject;
        var authorized = admin ? await AdminAsync(SubscriptionPermissionNames.Activate, ct) : await OwnDoctorAsync(SubscriptionPermissionNames.RequestChangeOwn, ct);
        if (!authorized.HasValue) return Result<PracticeAddOnRequestView>.Fail(SubscriptionErrors.Denied());
        var owner = await store.AddOnRequestDoctorIdAsync(command.RequestId, ct);
        if (owner is null || !admin && owner != authorized) return Result<PracticeAddOnRequestView>.Fail(SubscriptionErrors.NotFound);
        await store.AcquireSubscriptionCapacityLockAsync(owner.Value, ct);
        var actor = currentUser.UserId!.Value;
        var key = command.Key.Trim();
        var fingerprint = MutationFingerprint(new { Operation = "AddOnReview", actor, Command = command with { Key = key } });
        var replay = await ReplayAddOnAsync(key, fingerprint, actor, ct);
        if (replay is not null) return replay;
        var request = (await store.AddOnRequestAsync(command.RequestId, ct))!;
        var version = RowVersionCodec.Decode(command.RowVersion);
        if (version is null || !request.RowVersion.AsSpan().SequenceEqual(version))
            return Result<PracticeAddOnRequestView>.Fail(SubscriptionErrors.Conflict("StaleRowVersion"));
        var now = clock.UtcNow;
        Result result;
        if (command.Operation is PracticeAddOnReview.Confirm or PracticeAddOnReview.AcceptRevision)
        {
            var quote = await CurrentAddOnQuoteAsync(request, now, ct);
            if (quote.IsFailure) return Result<PracticeAddOnRequestView>.Fail(quote.Errors);
            if (quote.Value.QuoteVersion != command.QuoteVersion ||
                command.Operation == PracticeAddOnReview.Confirm && quote.Value.QuoteVersion != QuoteView(request.AcceptedQuote).QuoteVersion)
                return Result<PracticeAddOnRequestView>.Fail(AddOnQuoteChanged(quote.Value));
            result = command.Operation == PracticeAddOnReview.Confirm
                ? await ActivateAddOnsAsync(request, command, quote.Value.Quote, actor, key, now, ct)
                : request.AcceptRevision(quote.Value.Quote, now);
        }
        else
            result = request.Review(command.Operation == PracticeAddOnReview.Reject ? PracticeAddOnRequestStatus.Rejected : PracticeAddOnRequestStatus.Cancelled,
                actor, now, command.Reason);
        return result.IsFailure ? Result<PracticeAddOnRequestView>.Fail(result.Errors)
            : await SaveAddOnRequestAsync(request, key, fingerprint, actor, now, $"AddOn{command.Operation}", ct);
    }

    private async Task<Result> ActivateAddOnsAsync(PracticeAddOnRequest request, ReviewPracticeAddOnRequest command, PracticeAddOnQuote quote,
        Guid actor, string key, DateTime now, CancellationToken ct)
    {
        if (command.AmountReceived != quote.AmountPayable) return Result.Fail(SubscriptionErrors.Invalid("PaymentAmountMismatch"));
        if (!options.CurrentValue.PaymentMethods.Cash) return Result.Fail(SubscriptionErrors.Invalid("PaymentMethodDisabled"));
        if (command.PaidAtUtc is { } paidAt && (paidAt.Kind != DateTimeKind.Utc || paidAt > now))
            return Result.Fail(SubscriptionErrors.Invalid("InvalidPaymentTimestamp"));
        if (await store.PaymentByKeyAsync(key, ct) is not null) return Result.Fail(SubscriptionErrors.Conflict("PaymentAlreadyRecorded"));
        var period = (await store.FindAsync(quote.SubscriptionId, ct))!;
        var allocation = (await store.AllocationAsync(quote.PracticeId, ct))!;
        var payment = new SubscriptionPayment(Guid.NewGuid(), period.Id, SubscriptionPaymentType.AddOnPurchase, SubscriptionPaymentMethod.Cash,
            quote.AmountPayable, period.Currency, command.PaidAtUtc ?? now, actor, command.Reference, null, key, now);
        store.Add(payment);
        var lines = new List<SubscriptionPaymentBreakdown>();
        foreach (var module in quote.Modules)
        {
            var grant = new PracticeAddOnPeriod(period, allocation, module, now, now, module.AcceptedAmount, 0, payment.Id, request.Id);
            store.Add(grant);
            lines.Add(new(module.Code, module.AcceptedAmount, 0, grant.Id));
        }
        payment.RecordBreakdown(lines);
        foreach (var line in payment.Lines) store.Add(line);
        if (quote.Modules.Any(m => m.Features.Any(f => f.Code == PracticeAddOnCatalog.Scheduling)))
            await lifecycle.InvalidatePracticeAsync(quote.PracticeId, quote.DoctorId, $"add-on:{request.Id}", ct);
        return request.Review(PracticeAddOnRequestStatus.Confirmed, actor, now, quote: quote);
    }

    private async Task<Result<PracticeAddOnRequestView>?> ReplayAddOnAsync(string key, string fingerprint, Guid actor, CancellationToken ct)
    {
        var receipt = await store.ReceiptAsync(key, ct);
        if (receipt is null)
            return await store.PaymentByKeyAsync(key, ct) is null ? null
                : Result<PracticeAddOnRequestView>.Fail(SubscriptionErrors.Conflict("IdempotencyConflict"));
        if (receipt.ActorId != actor || receipt.Fingerprint != fingerprint || await store.AddOnRequestAsync(receipt.ResultId, ct) is not { } previous)
            return Result<PracticeAddOnRequestView>.Fail(SubscriptionErrors.Conflict("IdempotencyConflict"));
        return Result<PracticeAddOnRequestView>.Ok(RequestView(previous));
    }

    private async Task<Result<PracticeAddOnRequestView>> SaveAddOnRequestAsync(PracticeAddOnRequest request, string key,
        string fingerprint, Guid actor, DateTime now, string eventType, CancellationToken ct)
    {
        var period = (await store.FindAsync(request.SubscriptionId, ct))!;
        lifecycle.History(period, eventType, period.Status, actor, request.Reason, "add-on:" + key,
            metadata: new { request.Id, request.PracticeId, request.Status, AcceptedQuote = request.AcceptedQuote }, eventAtUtc: now);
        store.Add(new SubscriptionMutationReceipt(key, actor, fingerprint, request.Id, now));
        await store.SaveChangesAsync(ct);
        return Result<PracticeAddOnRequestView>.Ok(RequestView(request));
    }
}

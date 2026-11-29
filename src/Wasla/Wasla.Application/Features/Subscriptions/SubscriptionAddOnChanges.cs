using System.Text.Json;
using BuildingBlock.Application.Abstraction;
using BuildingBlock.Application.Abstraction.Persistence;
using BuildingBlock.Domain.Results;
using FluentValidation;
using Wasla.Application.Features.Doctors;
using Wasla.Application.Persistence;
using Wasla.Domain.Subscriptions;

namespace Wasla.Application.Features.Subscriptions;

public sealed record UpgradeAddOnQuoteQuery(Guid ScopeId, string? TargetPlan = null, Guid? RequestId = null, bool Admin = false) : IQuery<UpgradeAddOnQuote>;
public sealed record AcceptUpgradeAddOnQuote(Guid ContractId, Guid RequestId, string RowVersion, string QuoteVersion, string Key)
    : ICommand<SubscriptionDetails>, ITransactionalCommand<WaslaWritePersistence>;
public sealed record RenewalModuleOption(PracticeAddOnDefinition Module, string State, decimal FullPeriodPrice, bool Proposed);
public sealed record RenewalPracticeOptions(Guid PracticeId, Guid AllocationId, IReadOnlyList<RenewalModuleOption> Modules);
public sealed record RenewalAddOnLine(Guid PracticeId, Guid AllocationId, PracticeAddOnTerms Terms);
public sealed record RenewalAddOnQuote(Guid SourceSubscriptionId, BillingCycle? BillingCycle, decimal BaseAmount, decimal AddOnAmount,
    decimal AmountPayable, IReadOnlyList<RenewalPracticeOptions> Practices, IReadOnlyList<RenewalAddOnLine> AddOns, string QuoteVersion);

internal sealed class AcceptUpgradeAddOnQuoteValidator : AbstractValidator<AcceptUpgradeAddOnQuote>
{
    public AcceptUpgradeAddOnQuoteValidator()
    {
        RuleFor(x => x.ContractId).NotEmpty();
        RuleFor(x => x.RequestId).NotEmpty();
        RuleFor(x => x.RowVersion).Must(RowVersionCodec.IsValid);
        RuleFor(x => x.QuoteVersion).NotEmpty().Length(64);
        RuleFor(x => x.Key).NotEmpty().MaximumLength(150);
    }
}

internal sealed class UpgradeAddOnQuoteHandler(SubscriptionManager manager) : IQueryHandler<UpgradeAddOnQuoteQuery, UpgradeAddOnQuote>,
    ICommandHandler<AcceptUpgradeAddOnQuote, SubscriptionDetails>
{
    public Task<Result<UpgradeAddOnQuote>> Handle(UpgradeAddOnQuoteQuery request, CancellationToken ct) => manager.PreviewAddOnUpgradeAsync(request, ct);
    public Task<Result<SubscriptionDetails>> Handle(AcceptUpgradeAddOnQuote request, CancellationToken ct) => manager.AcceptAddOnUpgradeAsync(request, ct);
}

public sealed partial class SubscriptionManager
{
    internal static Error AddOnLifecycleQuoteChanged(string quoteVersion, decimal amountPayable) => Error.Conflict("Subscription.AddOnQuoteChanged",
        "The commercial quote changed. Accept the current quote before confirming.",
        JsonSerializer.Serialize(new { quoteVersion, amountPayable }));

    public async Task<Result<UpgradeAddOnQuote>> PreviewAddOnUpgradeAsync(UpgradeAddOnQuoteQuery request, CancellationToken ct)
    {
        var now = clock.UtcNow;
        DoctorSubscription? source;
        SubscriptionTerms target;
        decimal difference;
        if (request.Admin)
        {
            if (await AdminAsync(SubscriptionPermissionNames.ReviewChangeRequests, ct) is null)
                return Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.Denied());
            source = await store.FindAsync(request.ScopeId, ct);
            var change = source is null || request.RequestId is not { } requestId ? null : await PendingUpgradeAsync(source.Id, requestId, ct);
            if (change is null) return Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.NotFound);
            target = change.TargetTerms;
            difference = change.DifferenceAmount;
        }
        else
        {
            var owner = await OwnDoctorAsync(SubscriptionPermissionNames.ViewOwn, ct);
            if (owner is null) return Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.Denied());
            source = await store.EffectivePeriodAsync(request.ScopeId, now, ct);
            if (source?.DoctorId != owner) return Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.NotFound);
            if (request.RequestId is { } requestId)
            {
                var change = await PendingUpgradeAsync(source!.Id, requestId, ct);
                return change is null ? Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.NotFound)
                    : Result<UpgradeAddOnQuote>.Ok((await UpgradeQuoteAsync(source, change.TargetTerms, change.DifferenceAmount, now, ct)).Quote);
            }
            if (!EligibleAddOnPeriod(source)) return Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.NotFound);
            var resolved = await resolver.ResolveAsync(new(source!.Terms.ProductCode, request.TargetPlan ?? "", source.BillingCycle), ct);
            if (resolved.IsFailure) return Result<UpgradeAddOnQuote>.Fail(resolved.Errors);
            target = resolved.Value;
            difference = target.PriceAmount - source.PriceAmount;
            if (difference <= 0 || target.PracticeLimit < source.PracticeLimit || target.ReceptionLimit < source.ReceptionLimit)
                return Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.Invalid("ChangeRequestInvalid"));
        }
        if (!source!.IsValidAt(now)) return Result<UpgradeAddOnQuote>.Fail(SubscriptionErrors.Denied("NotActive"));
        return Result<UpgradeAddOnQuote>.Ok((await UpgradeQuoteAsync(source, target, difference, now, ct)).Quote);
    }

    private async Task<SubscriptionChangeRequest?> PendingUpgradeAsync(Guid periodId, Guid requestId, CancellationToken ct) =>
        (await store.ChangesAsync(periodId, ct)).SingleOrDefault(c => c.Id == requestId &&
            c.ChangeType == SubscriptionChangeType.Upgrade && c.Status == SubscriptionChangeStatus.Pending);

    public async Task<Result<SubscriptionDetails>> AcceptAddOnUpgradeAsync(AcceptUpgradeAddOnQuote input, CancellationToken ct)
    {
        var owner = await OwnDoctorAsync(SubscriptionPermissionNames.RequestChangeOwn, ct);
        if (owner is null) return Result<SubscriptionDetails>.Fail(SubscriptionErrors.Denied());
        var actor = currentUser.UserId!.Value;
        await store.AcquireSubscriptionCapacityLockAsync(owner.Value, ct);
        var key = input.Key.Trim();
        var fingerprint = MutationFingerprint(new { Operation = "AcceptUpgradeAddOnQuote", actor, Input = input with { Key = key } });
        var receipt = await store.ReceiptAsync(key, ct);
        if (receipt is not null)
            return receipt.ActorId == actor && receipt.Fingerprint == fingerprint && await store.FindAsync(receipt.ResultId, ct) is { } prior && prior.DoctorId == owner
                ? Result<SubscriptionDetails>.Ok(await DetailsAsync(prior, false, ct))
                : Result<SubscriptionDetails>.Fail(SubscriptionErrors.Conflict("IdempotencyConflict"));
        if (await store.PaymentByKeyAsync(key, ct) is not null)
            return Result<SubscriptionDetails>.Fail(SubscriptionErrors.Conflict("IdempotencyConflict"));
        var now = clock.UtcNow;
        var period = await store.EffectivePeriodAsync(input.ContractId, now, ct);
        if (period?.DoctorId != owner) return Result<SubscriptionDetails>.Fail(SubscriptionErrors.NotFound);
        var change = await PendingUpgradeAsync(period!.Id, input.RequestId, ct);
        if (change is null) return Result<SubscriptionDetails>.Fail(SubscriptionErrors.NotFound);
        var row = RowVersionCodec.Decode(input.RowVersion);
        if (row is null || !change.RowVersion.AsSpan().SequenceEqual(row))
            return Result<SubscriptionDetails>.Fail(SubscriptionErrors.Conflict("StaleRowVersion"));
        var (quote, _) = await UpgradeQuoteAsync(period, change.TargetTerms, change.DifferenceAmount, now, ct);
        if (input.QuoteVersion != quote.QuoteVersion)
            return Result<SubscriptionDetails>.Fail(AddOnLifecycleQuoteChanged(quote.QuoteVersion, quote.AmountPayable));
        change.AcceptUpgradeQuote(quote);
        lifecycle.History(period, "UpgradeQuoteAccepted", period.Status, actor, null, $"upgrade-quote-accepted:{change.Id}:{key}",
            metadata: new { change.Id, Quote = quote }, eventAtUtc: now);
        store.Add(new SubscriptionMutationReceipt(key, actor, fingerprint, period.Id, now));
        await store.SaveChangesAsync(ct);
        return Result<SubscriptionDetails>.Ok(await DetailsAsync(period, false, ct));
    }

    private async Task<(UpgradeAddOnQuote Quote, PracticeAddOnPeriod[] Sources)> UpgradeQuoteAsync(DoctorSubscription period,
        SubscriptionTerms target, decimal difference, DateTime now, CancellationToken ct)
    {
        var allocations = (await store.AllocationsAsync(period.SubscriptionContractId, ct)).Select(a => a.Id).ToHashSet();
        var sources = (await store.AddOnPeriodsAsync(null, period.Id, ct))
            .Where(p => p.StatusAt(now) == PracticeAddOnStatus.Active && allocations.Contains(p.AllocationId) &&
                p.Features.All(f => target.Features.Any(t => t.FeatureId == f.FeatureId && t.AccessLevel >= f.AccessLevel)))
            .OrderBy(p => p.AllocationId).ThenBy(p => p.Code, StringComparer.Ordinal).ThenBy(p => p.Id).ToArray();
        var consumed = await store.AddOnCreditsAsync(sources.Select(p => p.Id).ToArray(), ct);
        sources = sources.Where(p => !consumed.Any(c => c.Id == p.Id)).ToArray();
        var credits = new List<UpgradeAddOnCredit>(sources.Length);
        decimal rawTotal = 0;
        decimal appliedTotal = 0;
        foreach (var source in sources)
        {
            var unused = PracticeAddOnPricing.UnusedValue(source.EffectivePaidAmount, source.PurchasedDays, source.EndsAtUtc, now);
            rawTotal += unused;
            var nextTotal = Math.Min(difference, PracticeAddOnPricing.Round(rawTotal));
            credits.Add(new(source.Id, source.AllocationId, source.Code,
                Math.Min(source.PurchasedDays, PracticeAddOnPricing.BillableDays(now, source.EndsAtUtc)),
                source.EffectivePaidAmount, unused, nextTotal - appliedTotal));
            appliedTotal = nextTotal;
        }
        var version = MutationFingerprint(new { period.Id, PeriodVersion = Convert.ToBase64String(period.RowVersion), Target = CanonicalTerms(target), difference, credits });
        return (new(period.Id, target.PlanCode, target.BillingCycle, difference, PracticeAddOnPricing.Round(rawTotal),
            appliedTotal, difference - appliedTotal, credits, version), sources);
    }

    private async Task<Result> ValidateRenewalAddOnIntentAsync(DoctorSubscription period, SubscriptionTerms target,
        IReadOnlyList<RetainedPracticeAllocation> retained, IReadOnlyList<RenewalAddOnSelection>? selections, string? version, DateTime now, CancellationToken ct)
    {
        if (selections is null && version is null) return Result.Ok();
        var start = period.EndsAtUtc > now ? period.EndsAtUtc.Value : now;
        var end = target.BillingCycle == BillingCycle.Annual ? start.AddYears(1) : start.AddMonths(1);
        var quote = await BuildRenewalAddOnsAsync(period, target, retained, selections, start, end, ct);
        if (quote.IsFailure) return Result.Fail(quote.Errors);
        return version == quote.Value.QuoteVersion ? Result.Ok() :
            Result.Fail(AddOnLifecycleQuoteChanged(quote.Value.QuoteVersion, quote.Value.AmountPayable));
    }

    private async Task<Result<RenewalAddOnQuote>> BuildRenewalAddOnsAsync(DoctorSubscription source, SubscriptionTerms target,
        IReadOnlyList<RetainedPracticeAllocation> retained, IReadOnlyList<RenewalAddOnSelection>? selections, DateTime start, DateTime end, CancellationToken ct,
        bool proposeExisting = false)
    {
        if (selections is not null && (selections.Count > retained.Count ||
            selections.Any(s => s is null || s.Codes is null || s.Codes.Count > PracticeAddOnCatalog.All.Count ||
                s.Codes.Distinct(StringComparer.Ordinal).Count() != s.Codes.Count ||
                s.Codes.Any(code => !PracticeAddOnCatalog.All.Any(m => m.Code == code)) || !retained.Any(r => r.PracticeId == s.PracticeId)) ||
            selections.Select(s => s.PracticeId).Distinct().Count() != selections.Count))
            return Result<RenewalAddOnQuote>.Fail(SubscriptionErrors.Invalid("InvalidAddOnSelection"));

        var lines = new List<RenewalAddOnLine>();
        var practiceOptions = new List<RenewalPracticeOptions>();
        var fullPlatform = target.Kind == SubscriptionKind.Paid && target.ProductCode == "FULL_PLATFORM" && target.BillingCycle.HasValue;
        if (!fullPlatform && selections?.Any(s => s.Codes.Count > 0) == true)
            return Result<RenewalAddOnQuote>.Fail(SubscriptionErrors.Invalid("AddOnIneligiblePeriod"));
        if (fullPlatform)
        {
            var history = await store.AddOnPeriodsAsync(null, source.Id, ct);
            var catalog = await store.CatalogAsync(ct);
            var settings = options.CurrentValue;
            var definitions = PracticeAddOnCatalog.Read(settings);
            foreach (var practice in retained.OrderBy(r => r.PracticeId))
            {
                var existing = history.Where(p => p.AllocationId == practice.AllocationId && p.SupersededAtUtc is null).Select(p => p.Code).ToHashSet();
                var selected = selections?.SingleOrDefault(s => s.PracticeId == practice.PracticeId)?.Codes ?? [];
                var includedFeatures = target.Features.Where(f => f.AccessLevel == FeatureAccessLevel.Full).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
                bool Proposed(PracticeAddOnDefinition m) => m.Enabled && existing.Contains(m.Code) && !m.Included(target.Features) &&
                    (m.RequiredFeature is null || includedFeatures.Contains(m.RequiredFeature) ||
                        definitions.Any(d => d.Enabled && existing.Contains(d.Code) && d.FeatureCodes.Contains(m.RequiredFeature)));
                if (proposeExisting && selections is null)
                    selected = definitions.Where(Proposed).Select(m => m.Code).ToArray();
                var granted = includedFeatures.Concat(definitions.Where(m => m.Enabled && selected.Contains(m.Code)).SelectMany(m => m.FeatureCodes)).ToHashSet(StringComparer.Ordinal);
                var available = new List<RenewalModuleOption>();
                foreach (var module in definitions)
                {
                    var included = module.Included(target.Features);
                    var dependencyMet = module.RequiredFeature is null || granted.Contains(module.RequiredFeature);
                    available.Add(new(module, included ? "Included" : !module.Enabled ? "Unavailable" : !dependencyMet ? "UnavailableDependency" : existing.Contains(module.Code) ? "Existing" : "Available",
                        module.Price(target.BillingCycle!.Value), Proposed(module)));
                    if (included || !selected.Contains(module.Code)) continue;
                    if (!dependencyMet) return Result<RenewalAddOnQuote>.Fail(SubscriptionErrors.Invalid("AddOnDependencyMissing"));
                    var terms = PracticeAddOnCatalog.Terms(module, settings, catalog.Features, target.BillingCycle!.Value, start, end, start);
                    if (terms is null || terms.Currency != target.Currency) return Result<RenewalAddOnQuote>.Fail(SubscriptionErrors.Conflict("AddOnCatalogUnavailable"));
                    lines.Add(new(practice.PracticeId, practice.AllocationId, terms));
                }
                practiceOptions.Add(new(practice.PracticeId, practice.AllocationId, available));
            }
        }
        var addOnAmount = lines.Sum(l => l.Terms.AcceptedAmount);
        var version = MutationFingerprint(new { source.Id, Target = CanonicalTerms(target), Retained = retained.OrderBy(r => r.AllocationId)
            .Select(r => new { r.PracticeId, r.AllocationId, Reception = r.ReceptionIds.Order() }).ToArray(), lines });
        return Result<RenewalAddOnQuote>.Ok(new(source.Id, target.BillingCycle, target.PriceAmount, addOnAmount, target.PriceAmount + addOnAmount,
            practiceOptions, lines, version));
    }

    private static SubscriptionTerms CanonicalTerms(SubscriptionTerms terms) => terms with
    {
        Features = terms.Features.OrderBy(f => f.Code, StringComparer.Ordinal).ToArray()
    };
}

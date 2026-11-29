using BuildingBlock.Application.Abstraction;
using BuildingBlock.Domain.Results;
using Wasla.Domain.Subscriptions;

namespace Wasla.Application.Features.Subscriptions;

public sealed record SubscriptionUpgradeRecommendationQuery(Guid ContractId, IReadOnlyList<RenewalAddOnSelection>? AdditionalSelections = null)
    : IQuery<IReadOnlyList<SubscriptionUpgradeRecommendation>>;
public sealed record SubscriptionUpgradeRecommendation(string CurrentPlan, string TargetPlan, BillingCycle BillingCycle,
    decimal CurrentFullPeriodCost, decimal TargetFullPeriodCost, decimal FullPeriodSavings, int CurrentPracticeCapacity,
    int TargetPracticeCapacity, int CurrentReceptionCapacity, int TargetReceptionCapacity, IReadOnlyList<RenewalAddOnSelection> RemainingAddOns,
    UpgradeAddOnQuote UpgradeQuote, bool Recommended);

internal sealed class SubscriptionUpgradeRecommendationHandler(SubscriptionManager manager)
    : IQueryHandler<SubscriptionUpgradeRecommendationQuery, IReadOnlyList<SubscriptionUpgradeRecommendation>>
{
    public Task<Result<IReadOnlyList<SubscriptionUpgradeRecommendation>>> Handle(SubscriptionUpgradeRecommendationQuery request, CancellationToken ct) =>
        manager.RecommendUpgradesAsync(request, ct);
}

public sealed partial class SubscriptionManager
{
    public async Task<Result<IReadOnlyList<SubscriptionUpgradeRecommendation>>> RecommendUpgradesAsync(SubscriptionUpgradeRecommendationQuery query, CancellationToken ct)
    {
        var owner = await OwnDoctorAsync(SubscriptionPermissionNames.ViewOwn, ct);
        if (!owner.HasValue) return Result<IReadOnlyList<SubscriptionUpgradeRecommendation>>.Fail(SubscriptionErrors.Denied());
        var now = clock.UtcNow;
        var period = await store.EffectivePeriodAsync(query.ContractId, now, ct);
        if (period?.DoctorId != owner || !EligibleAddOnPeriod(period)) return Result<IReadOnlyList<SubscriptionUpgradeRecommendation>>.Fail(SubscriptionErrors.NotFound);
        var allocationByPractice = (await store.AllocationsAsync(query.ContractId, ct)).ToDictionary(p => p.DoctorPracticeId, p => p.Id);
        var current = (await store.AddOnPeriodsAsync(null, period!.Id, ct))
            .Where(a => allocationByPractice.ContainsValue(a.AllocationId) && a.StatusAt(now) == PracticeAddOnStatus.Active)
            .ToLookup(a => a.AllocationId);
        var requested = query.AdditionalSelections ?? [];
        if (requested.Count > allocationByPractice.Count ||
            requested.Any(r => r is null || r.Codes is not { Count: >= 1 and <= 6 } || !allocationByPractice.ContainsKey(r.PracticeId)) ||
            requested.Select(r => r.PracticeId).Distinct().Count() != requested.Count)
            return Result<IReadOnlyList<SubscriptionUpgradeRecommendation>>.Fail(SubscriptionErrors.Invalid("InvalidAddOnSelection"));
        var proposed = new Dictionary<Guid, IReadOnlyList<PracticeAddOnTerms>>();
        foreach (var selection in requested)
        {
            var quote = await BuildAddOnQuoteAsync(owner.Value, selection.PracticeId, selection.Codes, now, null, ct);
            if (quote.IsFailure) return Result<IReadOnlyList<SubscriptionUpgradeRecommendation>>.Fail(quote.Errors);
            proposed.Add(selection.PracticeId, quote.Value.Quote.Modules);
        }

        var catalog = await store.CatalogAsync(ct);
        var plan = catalog.Plans.Single(p => p.Id == period.PlanId);
        var usage = await store.ContractUsageAsync(query.ContractId, ct);
        var cycle = period.BillingCycle!.Value;
        var baseTerms = period.Terms;
        var currentCost = period.PriceAmount + current.SelectMany(g => g).Sum(p => p.FullPeriodPrice) +
            proposed.Values.SelectMany(x => x).Sum(p => p.FullPeriodPrice);
        var definitions = PracticeAddOnCatalog.Read(options.CurrentValue).ToDictionary(m => m.Code, StringComparer.Ordinal);
        var result = new List<SubscriptionUpgradeRecommendation>();
        foreach (var higher in catalog.Plans.Where(p => p.ProductId == plan.ProductId && p.DisplayOrder > plan.DisplayOrder &&
            p.IsActive && p.IsPubliclySelectable).OrderBy(p => p.DisplayOrder))
        {
            var resolved = await resolver.ResolveAsync(new(baseTerms.ProductCode, higher.Code, cycle), ct, catalog);
            if (resolved.IsFailure) continue;
            var target = resolved.Value;
            if (target.PracticeLimit < Math.Max(period.PracticeLimit, usage.PracticeCount) ||
                target.ReceptionLimit < Math.Max(period.ReceptionLimit, usage.ReceptionCount) || target.PriceAmount < period.PriceAmount) continue;
            var remaining = allocationByPractice.OrderBy(p => p.Key).Select(p =>
                new RenewalAddOnSelection(p.Key, current[p.Value].Select(a => a.Code)
                    .Concat(proposed.GetValueOrDefault(p.Key)?.Select(a => a.Code) ?? [])
                    .Where(code => !definitions[code].Included(target.Features)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()))
                .Where(p => p.Codes.Count > 0).ToArray();
            if (remaining.SelectMany(p => p.Codes).Any(c => !definitions[c].Enabled)) continue;
            var targetCost = target.PriceAmount + remaining.SelectMany(p => p.Codes).Sum(c => definitions[c].Price(cycle));
            var (upgrade, _) = await UpgradeQuoteAsync(period, target, null, target.PriceAmount - period.PriceAmount, now, ct);
            result.Add(new(baseTerms.PlanCode, target.PlanCode, cycle, currentCost, targetCost, currentCost - targetCost,
                period.PracticeLimit, target.PracticeLimit, period.ReceptionLimit, target.ReceptionLimit, remaining, upgrade, targetCost < currentCost));
        }
        return Result<IReadOnlyList<SubscriptionUpgradeRecommendation>>.Ok(result.OrderBy(r => r.TargetFullPeriodCost).ToArray());
    }
}

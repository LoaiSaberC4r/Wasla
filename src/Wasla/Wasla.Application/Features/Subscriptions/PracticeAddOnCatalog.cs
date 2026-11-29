using Wasla.Domain.Subscriptions;

namespace Wasla.Application.Features.Subscriptions;

public sealed record PracticeAddOnDefinition(string Code, string Name, decimal MonthlyPrice, decimal AnnualPrice,
    IReadOnlyList<string> FeatureCodes, string? RequiredFeature = null, bool Enabled = true)
{
    public decimal Price(BillingCycle cycle) => cycle == BillingCycle.Annual ? AnnualPrice : MonthlyPrice;
    public bool Included(IReadOnlyList<SubscriptionFeatureTerms> features) =>
        FeatureCodes.All(code => features.Any(f => f.Code == code && f.AccessLevel == FeatureAccessLevel.Full));
}

public static class PracticeAddOnCatalog
{
    public const string Comparison = "CROSS_PRACTICE_COMPARISON";
    public const string Reports = "OPERATIONAL_REPORTS";
    public const string Scheduling = "ADVANCED_SEGMENTS_PRIORITY_QUOTA";

    public static async Task<bool> AdvancedSchedulingAsync(this ISubscriptionEntitlementService entitlements, Guid doctorId, Guid practiceId, CancellationToken ct) =>
        (await entitlements.EvaluateForPracticeAsync(doctorId, practiceId, Scheduling, FeatureAccessLevel.Full, ct)).IsSuccess;

    public static readonly IReadOnlyList<PracticeAddOnDefinition> All =
    [
        new("FINANCIAL_MANAGEMENT", "Financial Management", 149, 1490, ["OPERATING_EXPENSES", "SALARY_MANAGEMENT"]),
        new("ADVANCED_SCHEDULING", "Advanced Scheduling", 129, 1290, [Scheduling]),
        new("RECEPTION_HANDOVER", "Reception Handover", 99, 990, ["RECEPTION_HANDOVER"]),
        new("REPORTING_EXPORT", "Reporting & Export", 149, 1490, [Reports, "PDF_XLSX_EXPORT"]),
        new("ADVANCED_INSIGHTS", "Advanced Insights", 199, 1990, ["ADVANCED_RULE_BASED_INSIGHTS"]),
        new(Comparison, "Cross-Practice Comparison", 199, 1990, [Comparison], Reports)
    ];

    public static IReadOnlyList<PracticeAddOnDefinition> Read(SubscriptionCatalogOptions options) => All.Select(m =>
        options.AddOns.TryGetValue(m.Code, out var config)
            ? m with { MonthlyPrice = config.MonthlyPrice, AnnualPrice = config.AnnualPrice, Enabled = config.Enabled }
            : m).ToArray();

    public static PracticeAddOnTerms? Terms(PracticeAddOnDefinition definition, SubscriptionCatalogOptions options,
        IReadOnlyList<CommercialFeature> features, BillingCycle cycle, DateTime start, DateTime end, DateTime effective)
    {
        if (!definition.Enabled) return null;
        var snapshots = features.Where(f => f.IsActive && definition.FeatureCodes.Contains(f.Code))
            .OrderBy(f => f.Code, StringComparer.Ordinal).Select(f => new SubscriptionFeatureTerms(f.Id, f.Code, FeatureAccessLevel.Full)).ToArray();
        if (snapshots.Length != definition.FeatureCodes.Count) return null;
        var price = definition.Price(cycle);
        return new(definition.Code, options.CatalogVersion, cycle, options.Currency, price,
            PracticeAddOnPricing.Prorate(price, start, end, effective), snapshots);
    }
}

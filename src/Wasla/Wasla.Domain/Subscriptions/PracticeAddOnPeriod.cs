using BuildingBlock.Domain.EntitiesHelper;

namespace Wasla.Domain.Subscriptions;

public enum PracticeAddOnStatus { Scheduled = 1, Active = 2, Expired = 3, Superseded = 4 }

public sealed record PracticeAddOnTerms(string Code, string CatalogVersion, BillingCycle BillingCycle,
    string Currency, decimal FullPeriodPrice, decimal AcceptedAmount, IReadOnlyList<SubscriptionFeatureTerms> Features);

public sealed class PracticeAddOnPeriod : AggregateRoot<Guid>
{
    private readonly List<PracticeAddOnFeature> _features = [];
    private PracticeAddOnPeriod() { }

    public PracticeAddOnPeriod(DoctorSubscription period, PracticeSubscriptionAllocation allocation, PracticeAddOnTerms terms,
        DateTime startUtc, DateTime nowUtc, decimal cash, decimal credit, Guid? paymentId, Guid? requestId = null)
    {
        if (period.SubscriptionKind != SubscriptionKind.Paid || period.Terms.ProductCode != "FULL_PLATFORM" ||
            allocation.SubscriptionContractId != period.SubscriptionContractId || allocation.ReleasedAtUtc is not null ||
            startUtc < allocation.AllocatedFromUtc || startUtc < nowUtc || period.StartsAtUtc is not { } periodStart ||
            period.EndsAtUtc is not { } periodEnd || startUtc < periodStart || startUtc >= periodEnd ||
            terms.BillingCycle != period.BillingCycle || terms.Currency != period.Currency ||
            terms.FullPeriodPrice <= 0 || terms.AcceptedAmount > terms.FullPeriodPrice || cash < 0 || credit < 0 ||
            cash + credit != terms.AcceptedAmount || (cash > 0 && paymentId is null) ||
            terms.Features.Count == 0 || terms.Features.Select(x => x.FeatureId).Distinct().Count() != terms.Features.Count)
            throw new ArgumentException("Invalid purchased add-on terms.");

        Id = Guid.NewGuid();
        SubscriptionId = period.Id;
        AllocationId = allocation.Id;
        Code = terms.Code;
        BillingCycle = terms.BillingCycle;
        Currency = terms.Currency;
        CatalogVersion = terms.CatalogVersion;
        FullPeriodPrice = terms.FullPeriodPrice;
        CashPaidAmount = cash;
        AppliedCreditAmount = credit;
        PaymentId = paymentId;
        PurchaseRequestId = requestId;
        StartsAtUtc = startUtc;
        EndsAtUtc = periodEnd;
        PurchasedDays = PracticeAddOnPricing.BillableDays(startUtc, periodEnd);
        CreatedOnUtc = nowUtc;
        _features.AddRange(terms.Features.Select(f => new PracticeAddOnFeature(Id, f)));
    }

    public Guid SubscriptionId { get; private set; }
    public Guid AllocationId { get; private set; }
    public Guid? PaymentId { get; private set; }
    public Guid? PurchaseRequestId { get; private set; }
    public string Code { get; private set; } = "";
    public BillingCycle BillingCycle { get; private set; }
    public string Currency { get; private set; } = "";
    public string CatalogVersion { get; private set; } = "";
    public decimal FullPeriodPrice { get; private set; }
    public decimal CashPaidAmount { get; private set; }
    public decimal AppliedCreditAmount { get; private set; }
    public decimal EffectivePaidAmount => CashPaidAmount + AppliedCreditAmount;
    public int PurchasedDays { get; private set; }
    public DateTime StartsAtUtc { get; private set; }
    public DateTime EndsAtUtc { get; private set; }
    public DateTime? SupersededAtUtc { get; private set; }
    public DateTime CreatedOnUtc { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
    public IReadOnlyCollection<PracticeAddOnFeature> Features => _features.AsReadOnly();

    public PracticeAddOnStatus StatusAt(DateTime nowUtc) => nowUtc >= SupersededAtUtc ? PracticeAddOnStatus.Superseded :
        nowUtc < StartsAtUtc ? PracticeAddOnStatus.Scheduled : nowUtc < EndsAtUtc ? PracticeAddOnStatus.Active : PracticeAddOnStatus.Expired;

    public void Supersede(DateTime nowUtc)
    {
        if (StatusAt(nowUtc) != PracticeAddOnStatus.Active)
            throw new InvalidOperationException("Only an effective add-on can be superseded.");
        SupersededAtUtc = nowUtc;
    }
}

public sealed class PracticeAddOnFeature
{
    private PracticeAddOnFeature() { }
    internal PracticeAddOnFeature(Guid periodId, SubscriptionFeatureTerms feature)
    {
        PracticeAddOnPeriodId = periodId;
        FeatureId = feature.FeatureId;
        Code = feature.Code;
        AccessLevel = feature.AccessLevel;
    }

    public Guid PracticeAddOnPeriodId { get; private set; }
    public Guid FeatureId { get; private set; }
    public string Code { get; private set; } = "";
    public FeatureAccessLevel AccessLevel { get; private set; }
}

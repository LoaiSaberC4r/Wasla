using BuildingBlock.Domain.EntitiesHelper;

namespace Wasla.Domain.Subscriptions;

public sealed record SubscriptionPaymentBreakdown(string Code, decimal CashAmount, decimal CreditAmount, Guid? AddOnPeriodId = null);

public sealed class SubscriptionPaymentLine : Entity<Guid>
{
    private SubscriptionPaymentLine() { }

    internal SubscriptionPaymentLine(Guid paymentId, SubscriptionPaymentBreakdown item) : base(Guid.NewGuid())
    {
        PaymentId = paymentId;
        Code = item.Code;
        CashAmount = item.CashAmount;
        CreditAmount = item.CreditAmount;
        AddOnPeriodId = item.AddOnPeriodId;
    }

    public Guid PaymentId { get; private set; }
    public string Code { get; private set; } = "";
    public decimal CashAmount { get; private set; }
    public decimal CreditAmount { get; private set; }
    public Guid? AddOnPeriodId { get; private set; }
}

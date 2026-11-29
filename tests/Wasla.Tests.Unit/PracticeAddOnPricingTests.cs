using Wasla.Domain.Subscriptions;

namespace Wasla.Tests.Unit;

public sealed class PracticeAddOnPricingTests
{
    [Theory]
    [InlineData(2026, 11, 15, 75)]
    [InlineData(2026, 10, 15, 77)]
    [InlineData(2028, 2, 15, 72)]
    [InlineData(2026, 2, 15, 69)]
    public void Monthly_proration_uses_actual_days(int year, int month, int elapsed, int expected)
    {
        var start = new DateTime(year, month, 1, 9, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, PracticeAddOnPricing.Prorate(149m, start, start.AddMonths(1), start.AddDays(elapsed)));
    }

    [Fact]
    public void Annual_leap_period_uses_actual_days_and_counts_partial_days()
    {
        var start = new DateTime(2027, 7, 1, 9, 0, 0, DateTimeKind.Utc);
        var end = start.AddYears(1);
        Assert.Equal(366, PracticeAddOnPricing.BillableDays(start, end));
        Assert.Equal(1490m, PracticeAddOnPricing.Prorate(1490m, start, end, start));
        Assert.Equal(4m, PracticeAddOnPricing.Prorate(1490m, start, end, end.AddTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PracticeAddOnPricing.Prorate(1490m, start, end, end));
    }

    [Fact]
    public void Purchase_rounds_half_a_pound_up_only_after_computing_the_prorated_amount()
    {
        var start = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(75m, PracticeAddOnPricing.Prorate(149m, start, start.AddMonths(1), start.AddDays(15)));
        Assert.Equal(5m, PracticeAddOnPricing.Prorate(149m, start, start.AddMonths(1), start.AddDays(29).AddTicks(1)));
    }

    [Fact]
    public void Grant_uses_exclusive_bounds_and_cannot_be_superseded_twice_or_before_activation()
    {
        var now = DateTime.UnixEpoch;
        var start = now.AddDays(1);
        var actor = Guid.NewGuid();
        var period = DoctorSubscription.Select(Guid.NewGuid(), SubscriptionDomainTests.Terms(SubscriptionKind.Paid, BillingCycle.Monthly), now).Value;
        Assert.True(period.SchedulePaidPeriod(start, actor, now).IsSuccess);
        var allocation = new PracticeSubscriptionAllocation(Guid.NewGuid(), period.SubscriptionContractId, now, actor);
        var terms = new PracticeAddOnTerms("FINANCIAL_MANAGEMENT", "test", BillingCycle.Monthly, period.Currency, 149m, 149m,
            [new(Guid.NewGuid(), "OPERATING_EXPENSES", FeatureAccessLevel.Full)]);
        var grant = new PracticeAddOnPeriod(period, allocation, terms, start, now, 149m, 0m, Guid.NewGuid());

        Assert.Equal(PracticeAddOnStatus.Scheduled, grant.StatusAt(start.AddTicks(-1)));
        Assert.Throws<InvalidOperationException>(() => grant.Supersede(start.AddTicks(-1)));
        Assert.Equal(PracticeAddOnStatus.Active, grant.StatusAt(start));
        Assert.Equal(PracticeAddOnStatus.Expired, grant.StatusAt(grant.EndsAtUtc));
        grant.Supersede(start.AddDays(2));
        Assert.Equal(PracticeAddOnStatus.Active, grant.StatusAt(start.AddDays(1)));
        Assert.Equal(PracticeAddOnStatus.Superseded, grant.StatusAt(start.AddDays(2)));
        Assert.Throws<InvalidOperationException>(() => grant.Supersede(start.AddDays(3)));
    }

    [Fact]
    public void Credit_uses_effective_paid_value_and_cannot_exceed_it()
    {
        var end = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        Assert.Equal(50m, PracticeAddOnPricing.UnusedValue(75m, 15, end, end.AddDays(-10)));
        Assert.Equal(120m, PracticeAddOnPricing.UnusedValue(45m + 75m, 20, end, end.AddDays(-30)));
        Assert.Equal(6m, PracticeAddOnPricing.UnusedValue(120m, 20, end, end.AddTicks(-1)));
        Assert.Equal(0m, PracticeAddOnPricing.UnusedValue(120m, 20, end, end));
    }

    [Fact]
    public void Payment_lines_must_reconcile_with_cash_and_cannot_be_replaced()
    {
        var now = DateTime.UnixEpoch;
        var payment = new SubscriptionPayment(Guid.NewGuid(), Guid.NewGuid(), SubscriptionPaymentType.AddOnTransfer,
            SubscriptionPaymentMethod.Cash, 45, "EGP", now, Guid.NewGuid(), null, null, "test", now);
        Assert.Throws<ArgumentException>(() => payment.RecordBreakdown([new("FINANCIAL_MANAGEMENT", 120, 0)]));
        payment.RecordBreakdown([new("FINANCIAL_MANAGEMENT", 45, 75, Guid.NewGuid())]);
        var line = Assert.Single(payment.Lines);
        Assert.Equal(45, line.CashAmount);
        Assert.Equal(75, line.CreditAmount);
        Assert.Throws<ArgumentException>(() => payment.RecordBreakdown([new("FINANCIAL_MANAGEMENT", 45, 0)]));
    }
}

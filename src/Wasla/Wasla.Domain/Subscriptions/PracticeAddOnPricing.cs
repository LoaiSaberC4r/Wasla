namespace Wasla.Domain.Subscriptions;

public static class PracticeAddOnPricing
{
    public static int BillableDays(DateTime startUtc, DateTime endUtc)
    {
        var ticks = (endUtc - startUtc).Ticks;
        return ticks <= 0 ? 0 : (int)decimal.Ceiling((decimal)ticks / TimeSpan.TicksPerDay);
    }

    public static decimal Prorate(decimal fullPrice, DateTime periodStartUtc, DateTime periodEndUtc, DateTime effectiveUtc)
    {
        if (fullPrice < 0 || effectiveUtc < periodStartUtc || effectiveUtc >= periodEndUtc)
            throw new ArgumentOutOfRangeException(nameof(effectiveUtc));
        return Round(fullPrice * BillableDays(effectiveUtc, periodEndUtc) / BillableDays(periodStartUtc, periodEndUtc));
    }

    public static decimal UnusedValue(decimal paidValue, int purchasedDays, DateTime endUtc, DateTime effectiveUtc) =>
        paidValue * Math.Min(purchasedDays, BillableDays(effectiveUtc, endUtc)) / purchasedDays;

    public static decimal Round(decimal amount) => decimal.Round(amount, 0, MidpointRounding.AwayFromZero);
}

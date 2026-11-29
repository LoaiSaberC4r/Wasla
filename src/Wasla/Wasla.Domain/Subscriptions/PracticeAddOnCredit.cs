using BuildingBlock.Domain.EntitiesHelper;

namespace Wasla.Domain.Subscriptions;

public enum PracticeAddOnDisposition { Upgrade = 1, Transfer = 2, Released = 3 }

public sealed class PracticeAddOnCredit : Entity<Guid>
{
    private PracticeAddOnCredit() { }

    public PracticeAddOnCredit(PracticeAddOnPeriod source, Guid operationId, PracticeAddOnDisposition disposition,
        decimal calculated, decimal applied, DateTime nowUtc, Guid? replacementId = null, Guid? paymentId = null) : base(source.Id)
    {
        if (operationId == Guid.Empty || !Enum.IsDefined(disposition) || calculated < 0 || applied < 0 ||
            calculated > source.EffectivePaidAmount || applied > source.EffectivePaidAmount ||
            (replacementId.HasValue && disposition != PracticeAddOnDisposition.Transfer) ||
            (applied > 0 && disposition != PracticeAddOnDisposition.Upgrade && !replacementId.HasValue))
            throw new ArgumentException("Invalid credit disposition.");

        OperationId = operationId;
        Disposition = disposition;
        CalculatedAmount = calculated;
        AppliedAmount = applied;
        ReplacementId = replacementId;
        PaymentId = paymentId;
        CreatedOnUtc = nowUtc;
    }

    public Guid OperationId { get; private set; }
    public PracticeAddOnDisposition Disposition { get; private set; }
    public decimal CalculatedAmount { get; private set; }
    public decimal AppliedAmount { get; private set; }
    public Guid? ReplacementId { get; private set; }
    public Guid? PaymentId { get; private set; }
    public DateTime CreatedOnUtc { get; private set; }
}

using System.Text.Json;
using BuildingBlock.Domain.EntitiesHelper;

namespace Wasla.Domain.Subscriptions;

public sealed record PracticeTransferSelection(Guid TargetContractId, IReadOnlyList<Guid> ContinuedReceptionIds,
    IReadOnlyList<string> RetainedAddOnCodes, string AllocationVersion);
public sealed record PracticeTransferAddOnLine(Guid SourceAddOnId, string Code, string Disposition, decimal EffectivePaidAmount,
    int RemainingBillableDays, decimal CalculatedCredit, decimal AppliedCredit, decimal CashPayable, PracticeAddOnTerms? Replacement);
public sealed record PracticeTransferQuote(Guid DoctorId, Guid PracticeId, Guid SourceAllocationId, Guid? SourcePeriodId,
    Guid TargetPeriodId, string TargetPeriodVersion, DateTime TargetEndsAtUtc, PracticeTransferSelection Selection,
    IReadOnlyList<PracticeTransferAddOnLine> AddOns, IReadOnlyList<string> LostFeatures, string TargetPlan, BillingCycle? TargetBillingCycle,
    int TargetReceptionCapacity, IReadOnlyList<Guid> ExistingReceptionAssignments, IReadOnlyList<string> TargetIncludedModules,
    IReadOnlyList<string> EligibleReplacements)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? ValidUntilUtc { get; init; }
    public decimal AmountPayable => AddOns.Sum(l => l.CashPayable);
    public decimal AppliedCredit => AddOns.Sum(l => l.AppliedCredit);
}

public enum PracticeAddOnTransferStatus { PendingPayment = 1, Confirmed = 2, Cancelled = 3, Superseded = 4, Stale = 5 }

public sealed class PracticeAddOnTransfer : AggregateRoot<Guid>
{
    private PracticeAddOnTransfer() { }

    public PracticeAddOnTransfer(PracticeTransferQuote quote, Guid requestedBy, DateTime now)
    {
        Id = Guid.NewGuid();
        DoctorId = quote.DoctorId;
        PracticeId = quote.PracticeId;
        SourceAllocationId = quote.SourceAllocationId;
        TargetPeriodId = quote.TargetPeriodId;
        AcceptedQuoteJson = JsonSerializer.Serialize(quote);
        QuoteExpiresAtUtc = quote.ValidUntilUtc;
        RequestedBy = requestedBy;
        CreatedOnUtc = now;
        Status = PracticeAddOnTransferStatus.PendingPayment;
    }

    public Guid DoctorId { get; private set; }
    public Guid PracticeId { get; private set; }
    public Guid SourceAllocationId { get; private set; }
    public Guid TargetPeriodId { get; private set; }
    public string AcceptedQuoteJson { get; private set; } = "";
    public PracticeTransferQuote AcceptedQuote => JsonSerializer.Deserialize<PracticeTransferQuote>(AcceptedQuoteJson)!;
    public Guid RequestedBy { get; private set; }
    public DateTime CreatedOnUtc { get; private set; }
    public DateTime? QuoteExpiresAtUtc { get; private set; }
    public PracticeAddOnTransferStatus Status { get; private set; }
    public Guid? ClosedBy { get; private set; }
    public DateTime? ClosedOnUtc { get; private set; }
    public Guid? ConfirmedBy { get; private set; }
    public DateTime? ConfirmedOnUtc { get; private set; }
    public Guid? ResultAllocationId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public void Confirm(Guid actor, Guid allocationId, DateTime now)
    {
        if (!CanConfirmAt(now) || now < CreatedOnUtc || actor == Guid.Empty || allocationId == Guid.Empty)
            throw new InvalidOperationException("Invalid transfer confirmation.");
        Status = PracticeAddOnTransferStatus.Confirmed;
        ConfirmedBy = actor;
        ConfirmedOnUtc = now;
        ResultAllocationId = allocationId;
    }

    public bool CanConfirmAt(DateTime now) => Status == PracticeAddOnTransferStatus.PendingPayment &&
        (QuoteExpiresAtUtc is null || now < QuoteExpiresAtUtc);

    public void Close(Guid actor, DateTime now, bool replaced)
    {
        if (Status != PracticeAddOnTransferStatus.PendingPayment || now < CreatedOnUtc || actor == Guid.Empty)
            throw new InvalidOperationException("Invalid transfer closure.");
        Status = replaced ? PracticeAddOnTransferStatus.Superseded : PracticeAddOnTransferStatus.Cancelled;
        ClosedBy = actor;
        ClosedOnUtc = now;
    }
}

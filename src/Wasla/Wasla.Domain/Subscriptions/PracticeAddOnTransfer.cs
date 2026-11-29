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
    public decimal AmountPayable => AddOns.Sum(l => l.CashPayable);
    public decimal AppliedCredit => AddOns.Sum(l => l.AppliedCredit);
}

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
        RequestedBy = requestedBy;
        CreatedOnUtc = now;
    }

    public Guid DoctorId { get; private set; }
    public Guid PracticeId { get; private set; }
    public Guid SourceAllocationId { get; private set; }
    public Guid TargetPeriodId { get; private set; }
    public string AcceptedQuoteJson { get; private set; } = "";
    public PracticeTransferQuote AcceptedQuote => JsonSerializer.Deserialize<PracticeTransferQuote>(AcceptedQuoteJson)!;
    public Guid RequestedBy { get; private set; }
    public DateTime CreatedOnUtc { get; private set; }
    public Guid? ConfirmedBy { get; private set; }
    public DateTime? ConfirmedOnUtc { get; private set; }
    public Guid? ResultAllocationId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public void Confirm(Guid actor, Guid allocationId, DateTime now)
    {
        if (ConfirmedOnUtc is not null || now < CreatedOnUtc || actor == Guid.Empty || allocationId == Guid.Empty)
            throw new InvalidOperationException("Invalid transfer confirmation.");
        ConfirmedBy = actor;
        ConfirmedOnUtc = now;
        ResultAllocationId = allocationId;
    }
}
